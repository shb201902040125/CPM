using System;
using System.Collections.Generic;
using System.Threading;
using System.Security.Cryptography;

namespace CPM.CoreDataStructure.CSharp;

internal static class LeaseManagerTestHook
{
    internal static long LastGeneratedId;
}

/// <summary>
/// 中控租借管理器。运行于中控进程，管理所有租借生命周期。
/// </summary>
public unsafe class LeaseManager
{
    private readonly byte* _regionBase;
    private readonly SharedMemoryRegionHeader* _header;
    private readonly BitmapManager* _leaseBitmap;
    private readonly CopyOnWriteManager* _cowManager;
    private readonly int _maxLeaseCount;
    private readonly Dictionary<long, EventWaitHandle> _cancelEvents = new();
    private readonly object _eventLock = new();

    // ID = hash(installation namespace, monotonically reserved sequence). Sequence blocks
    // are durably reserved before publication. Crashes waste IDs, never recycle them.
    private const int IdBlockSize = 4096;
    private const string IdAllocatorName = "Global\\CPM.IdAllocator.v1";
    private static readonly object IdBlockLock = new();
    private static long _nextIdInBlock;
    private static long _endIdInBlock;

    private static string GetIdStateDirectory()
    {
        string? configured = Environment.GetEnvironmentVariable("CPM_ID_STATE_DIR");
        if (!string.IsNullOrWhiteSpace(configured))
        {
            Directory.CreateDirectory(configured);
            return configured;
        }

        // In a source checkout, all configurations locate the same project-level store.
        // Installed builds use per-user persistent storage instead of a possibly read-only exe directory.
        // For cross-account/global event-ID uniqueness, deployments must configure CPM_ID_STATE_DIR
        // to a shared writable store; per-user fallback is unique only within that account.
        for (DirectoryInfo? current = new(AppContext.BaseDirectory); current is not null; current = current.Parent)
        {
            if (File.Exists(Path.Combine(current.FullName, "CPM.csproj")))
            {
                string projectState = Path.Combine(current.FullName, ".cpm-state");
                Directory.CreateDirectory(projectState);
                return projectState;
            }
        }

        string userState = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CPM", "IdState");
        Directory.CreateDirectory(userState);
        return userState;
    }

    public LeaseManager(byte* regionBase, CopyOnWriteManager* cowManager)
    {
        if (regionBase == null) throw new ArgumentNullException(nameof(regionBase));
        if (cowManager == null) throw new ArgumentNullException(nameof(cowManager));
        _regionBase = regionBase;
        _header = (SharedMemoryRegionHeader*)regionBase;
        _maxLeaseCount = _header->ControlBlockCount;
        if (_maxLeaseCount < 0) throw new ArgumentOutOfRangeException(nameof(regionBase), "Invalid control block count.");
        if (_header->TotalSize <= 0 || _header->LeaseBitmapOffset < 0 || _header->LeaseBitmapSize < BitmapManager.GetRequiredSize(_maxLeaseCount) ||
            (long)_header->LeaseBitmapOffset + _header->LeaseBitmapSize > _header->TotalSize ||
            _header->ControlBlockZoneOffset < 0 || (long)_header->ControlBlockZoneOffset + (long)_maxLeaseCount * 64 > _header->TotalSize ||
            _header->DataZoneOffset < 0 || _header->DataZoneLength < 0 ||
            (long)_header->DataZoneOffset + _header->DataZoneLength > _header->TotalSize)
            throw new ArgumentException("Shared memory layout is invalid.", nameof(regionBase));
        _leaseBitmap = (BitmapManager*)(regionBase + _header->LeaseBitmapOffset);
        _cowManager = cowManager;
    }

    /// <summary>中控：授予租借。返回租借索引（句柄）。</summary>
    public int GrantLease(int requesterId, int dataOffset, int length, bool enableCow, int timeoutMs = 5000, LeaseType leaseType = LeaseType.Write)
    {
        ValidateLeaseRequest(requesterId, dataOffset, length, timeoutMs, leaseType);
        if (!_leaseBitmap->TryAcquireFirstZero(out var index))
            throw new InvalidOperationException("No available lease control block.");
        if (index < 0 || index >= _maxLeaseCount)
        {
            if (index >= 0) _leaseBitmap->Clear(index);
            throw new InvalidOperationException("Lease bitmap capacity exceeds the control block count.");
        }

        int backupOffset = -1;
        long snowflake = 0;
        EventWaitHandle? evt = null;
        bool eventAdded = false;
        try
        {
            if (enableCow)
            {
                byte* source = _regionBase + _header->DataZoneOffset + dataOffset;
                backupOffset = _cowManager->AcquireBackupAndCopy(source, length);
                if (backupOffset < 0) throw new InvalidOperationException("COW backup space exhausted.");
            }

            snowflake = GenerateSnowflakeId();
            evt = CrossProcessCancelToken.CreateGlobalEvent(snowflake);
            lock (_eventLock)
            {
                _cancelEvents.Add(snowflake, evt);
                eventAdded = true;
            }

            var cbPtr = GetControlBlock(index);
            cbPtr->SetBlockOffset(dataOffset);
            cbPtr->SetBlockLength(length);
            cbPtr->SetLeaseHolder(requesterId);
            cbPtr->SetLeaseType((int)leaseType);
            cbPtr->SetState(LeaseState.Leased);
            cbPtr->SetCancelTokenSnowflakeId(snowflake);
            cbPtr->SetBackupOffset(backupOffset);
            cbPtr->SetTimeoutMs(timeoutMs);
            return index;
        }
        catch
        {
            if (eventAdded)
            {
                lock (_eventLock) _cancelEvents.Remove(snowflake);
            }
            evt?.Dispose();
            if (backupOffset >= 0) _cowManager->ReleaseBackup(backupOffset, length);
            GetControlBlock(index)->Clear();
            _leaseBitmap->Clear(index);
            throw;
        }
    }

    public void RequestCancel(int leaseIndex)
    {
        var cbPtr = GetControlBlock(leaseIndex);
        if (!cbPtr->TryTransitionState(LeaseState.Leased, LeaseState.CancelRequested)) return;
        CrossProcessCancelToken.Signal(cbPtr->CancelTokenSnowflakeId);
    }

    /// <summary>中控：强制回收（超时后调用）。活动客户端写入竞争尚未解决。</summary>
    public void ForceRecycle(int leaseIndex)
    {
        var cbPtr = GetControlBlock(leaseIndex);
        var state = (LeaseState)Volatile.Read(ref *(int*)((byte*)cbPtr + 20));
        if (state == LeaseState.Free) return;

        int backupOffset = cbPtr->BackupOffset;
        int length = cbPtr->BlockLength;
        int dataOffset = cbPtr->BlockOffset;
        if (backupOffset >= 0)
        {
            ValidateDataRange(dataOffset, length);
            byte* target = _regionBase + _header->DataZoneOffset + dataOffset;
            _cowManager->RestoreFromBackup(target, backupOffset, length);
            _cowManager->ReleaseBackup(backupOffset, length);
            Console.WriteLine($"[WARNING] Lease {leaseIndex} force-recycled. Data restored from COW backup.");
        }
        DisposeCancelEvent(cbPtr->CancelTokenSnowflakeId);
        cbPtr->Clear();
        _leaseBitmap->Clear(leaseIndex);
    }

    /// <summary>中控：正常归还租借。</summary>
    public void ReleaseLease(int leaseIndex)
    {
        var cbPtr = GetControlBlock(leaseIndex);
        int backupOffset = cbPtr->BackupOffset;
        int length = cbPtr->BlockLength;
        if (backupOffset >= 0) _cowManager->ReleaseBackup(backupOffset, length);
        DisposeCancelEvent(cbPtr->CancelTokenSnowflakeId);
        cbPtr->Clear();
        _leaseBitmap->Clear(leaseIndex);
    }

    private void ValidateLeaseRequest(int requesterId, int dataOffset, int length, int timeoutMs, LeaseType leaseType)
    {
        if (requesterId < 0) throw new ArgumentOutOfRangeException(nameof(requesterId));
        if (length <= 0) throw new ArgumentOutOfRangeException(nameof(length));
        if (timeoutMs < 0) throw new ArgumentOutOfRangeException(nameof(timeoutMs));
        if (leaseType != LeaseType.Read && leaseType != LeaseType.Write) throw new ArgumentOutOfRangeException(nameof(leaseType));
        ValidateDataRange(dataOffset, length);
    }

    private void ValidateDataRange(int dataOffset, int length)
    {
        if (dataOffset < 0 || length < 0 || dataOffset > _header->DataZoneLength || length > _header->DataZoneLength - dataOffset)
            throw new ArgumentOutOfRangeException(nameof(dataOffset), "Lease range exceeds the data zone.");
    }

    private SharedMemoryLeaseControlBlock* GetControlBlock(int index)
    {
        if ((uint)index >= (uint)_maxLeaseCount) throw new ArgumentOutOfRangeException(nameof(index));
        long offset = (long)_header->ControlBlockZoneOffset + (long)index * 64;
        if (offset < 0 || offset + 64 > _header->TotalSize) throw new InvalidOperationException("Control block lies outside shared memory.");
        return (SharedMemoryLeaseControlBlock*)(_regionBase + offset);
    }

    private void DisposeCancelEvent(long snowflake)
    {
        lock (_eventLock)
        {
            if (_cancelEvents.TryGetValue(snowflake, out var evt))
            {
                _cancelEvents.Remove(snowflake);
                evt.Dispose();
            }
        }
    }

    private static long GenerateSnowflakeId()
    {
        lock (IdBlockLock)
        {
            if (_nextIdInBlock >= _endIdInBlock)
                ReserveIdBlock();

            long id = _nextIdInBlock++;
            LeaseManagerTestHook.LastGeneratedId = id;
            return id;
        }
    }

    private static void ReserveIdBlock()
    {
        string directory = GetIdStateDirectory();
        string path = Path.Combine(directory, "id-high-watermark.bin");
        using var mutex = new Mutex(false, IdAllocatorName);
        bool acquired = false;
        try
        {
            try { acquired = mutex.WaitOne(); }
            catch (AbandonedMutexException) { acquired = true; }
            if (!acquired) throw new InvalidOperationException("Unable to acquire CPM ID allocator lock.");

            long highWatermark = 0;
            if (File.Exists(path))
            {
                byte[] data = File.ReadAllBytes(path);
                if (data.Length != sizeof(long) + 32) throw new InvalidDataException("CPM ID allocator record is corrupt.");
                byte[] payload = data.AsSpan(0, sizeof(long)).ToArray();
                byte[] checksum = SHA256.HashData(payload);
                if (!CryptographicOperations.FixedTimeEquals(checksum, data.AsSpan(sizeof(long))))
                    throw new InvalidDataException("CPM ID allocator checksum mismatch; refusing IDs to prevent reuse.");
                highWatermark = BitConverter.ToInt64(payload);
            }

            long next = checked(highWatermark + 1);
            long end = checked(highWatermark + IdBlockSize);
            byte[] counter = BitConverter.GetBytes(end);
            byte[] record = new byte[sizeof(long) + 32];
            counter.CopyTo(record, 0);
            SHA256.HashData(counter).CopyTo(record, sizeof(long));
            string temp = Path.Combine(directory, $"id-high-watermark-{Guid.NewGuid():N}.tmp");
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
            {
                stream.Write(record);
                stream.Flush(flushToDisk: true);
            }
            if (File.Exists(path))
            {
                string backup = Path.Combine(directory, $"id-high-watermark-{Guid.NewGuid():N}.bak");
                File.Replace(temp, path, backup, ignoreMetadataErrors: true);
                File.Delete(backup);
            }
            else File.Move(temp, path);

            _nextIdInBlock = next;
            _endIdInBlock = checked(end + 1);
        }
        finally
        {
            if (acquired) mutex.ReleaseMutex();
        }
    }
}
