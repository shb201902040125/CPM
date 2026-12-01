using System.Runtime.CompilerServices;

namespace CPM.CoreDataStructure.CSharp;

/// <summary>
/// 代理窗口库。用户进程通过此库与中控交互。
/// 所有 API 内部执行租借状态校验、信号量检查、边界校验。
/// </summary>
public unsafe class AgentWindowLibrary : IDisposable
{
    private byte* _regionBase;
    private SharedMemoryRegionHeader* _header;
    private int _processId;
    private bool _connected;
    private readonly Dictionary<long, EventWaitHandle> _cancelCache = new();

    /// <summary>
    /// 重新初始化并连接至中控共享内存。
    /// </summary>
    public void Connect(byte* sharedMemoryBase, int processId)
    {
        _regionBase = sharedMemoryBase;
        _header = (SharedMemoryRegionHeader*)sharedMemoryBase;
        _processId = processId;
        _connected = true;
    }

    /// <summary>
    /// 申请空间（向中控发起租借请求）。
    /// 实际生产环境应通过 IPC 通知中控，中控调用 LeaseManager.GrantLease。
    /// 此处为简化，假设中控已预先分配并返回 LeaseIndex。
    /// </summary>
    public int AllocateSpace(int leaseIndex)
    {
        EnsureConnected();
        return leaseIndex;
    }

    /// <summary>
    /// 向指定租借空间写入数据。
    /// </summary>
    public void Write(int leaseIndex, int offset, ReadOnlySpan<byte> data)
    {
        EnsureConnected();
        var cbPtr = GetControlBlock(leaseIndex);

        if (cbPtr->LeaseType != (int)LeaseType.Write)
            throw new UnauthorizedAccessException(
                "Lease does not grant write permission.");

        if (cbPtr->LeaseHolderId != _processId)
            throw new UnauthorizedAccessException("Lease holder mismatch.");

        var state = cbPtr->State;
        if (state != LeaseState.Leased)
            throw new InvalidOperationException($"Lease state invalid: {state}");

        long snowflake = cbPtr->CancelTokenSnowflakeId;
        if (CheckCancel(snowflake))
            throw new OperationCanceledException("Operation canceled by control center.");

        ValidateDataRange(cbPtr->BlockOffset, cbPtr->BlockLength, offset, data.Length);

        // ★ 记录写入前的代际标识（雪花ID），用于写后校验
        long versionBefore = cbPtr->CancelTokenSnowflakeId;

        byte* target = _regionBase + _header->DataZoneOffset + cbPtr->BlockOffset + offset;
        fixed (byte* src = data)
        {
            Unsafe.CopyBlock(target, src, (uint)data.Length);
        }

        // ★ 确保上面的写入指令先执行完毕，再执行下面的校验读取
        Interlocked.MemoryBarrier();

        // ★ 写后双重校验：状态必须仍是 Leased，且代际标识不能变
        // 若租借被 ForceRecycle 后重新 GrantLease，雪花ID会改变，此处能检测出来
        if (cbPtr->State != LeaseState.Leased || cbPtr->CancelTokenSnowflakeId != versionBefore)
        {
            throw new InvalidOperationException(
                "Lease was revoked or recycled during write. Data may be corrupt.");
        }
    }

    /// <summary>
    /// 从指定租借空间读取数据。
    /// </summary>
    public void Read(int leaseIndex, int offset, Span<byte> buffer)
    {
        EnsureConnected();
        var cbPtr = GetControlBlock(leaseIndex);

        if (cbPtr->LeaseHolderId != _processId)
            throw new UnauthorizedAccessException("Lease holder mismatch.");

        var state = cbPtr->State;
        if (state != LeaseState.Leased && state != LeaseState.CancelRequested)
            throw new InvalidOperationException($"Lease state invalid: {state}");

        ValidateDataRange(cbPtr->BlockOffset, cbPtr->BlockLength, offset, buffer.Length);

        byte* source = _regionBase + _header->DataZoneOffset + cbPtr->BlockOffset + offset;
        fixed (byte* dest = buffer)
        {
            Unsafe.CopyBlock(dest, source, (uint)buffer.Length);
        }
    }

    /// <summary>
    /// 注销自己申请的空间（归还租借）。
    /// 实际应通过 IPC 通知中控 ReleaseLease。
    /// </summary>
    public void Release(int leaseIndex)
    {
        EnsureConnected();
        var cbPtr = GetControlBlock(leaseIndex);
        if (cbPtr->LeaseHolderId == _processId)
        {
            // ★ 清理该租借关联的取消事件缓存
            long snowflake = cbPtr->CancelTokenSnowflakeId;
            if (snowflake != 0 && _cancelCache.TryGetValue(snowflake, out var evt))
            {
                evt.Dispose();
                _cancelCache.Remove(snowflake);
            }
        
            cbPtr->SetState(LeaseState.Free);
        }
    }

    /// <summary>
    /// 注销并断开中控连接。
    /// </summary>
    public void Disconnect()
    {
        _connected = false;
        _regionBase = (byte*)0;
        _header = null;
    }

    public void Dispose()
    {
        foreach (var evt in _cancelCache.Values)
            evt.Dispose();
        _cancelCache.Clear();
        Disconnect();
    }

    private void EnsureConnected()
    {
        if (!_connected || _regionBase == (byte*)0)
            throw new InvalidOperationException("Not connected to control center.");
    }

    private SharedMemoryLeaseControlBlock* GetControlBlock(int leaseIndex)
    {
        if (leaseIndex < 0 || leaseIndex >= _header->ControlBlockCount)
            throw new ArgumentOutOfRangeException(nameof(leaseIndex));

        int regionSize = _header->TotalSize;
        int controlOffset = _header->ControlBlockZoneOffset;
        int controlCount = _header->ControlBlockCount;
        if (regionSize <= 0 || controlOffset < 0 || controlCount < 0 ||
            (long)controlOffset + (long)controlCount * SharedMemoryLeaseControlBlock.GetRequiredSize() > regionSize)
            throw new InvalidOperationException("Shared-memory control-block layout is invalid.");

        return (SharedMemoryLeaseControlBlock*)(_regionBase + controlOffset + leaseIndex * SharedMemoryLeaseControlBlock.GetRequiredSize());
    }

    private void ValidateDataRange(int blockOffset, int blockLength, int offset, int length)
    {
        int regionLength = _header->DataZoneLength;
        int dataZoneOffset = _header->DataZoneOffset;
        int totalSize = _header->TotalSize;
        if (regionLength < 0 || dataZoneOffset < 0 || totalSize <= 0 ||
            (long)dataZoneOffset + regionLength > totalSize ||
            blockOffset < 0 || blockLength < 0 || offset < 0 || length < 0 ||
            (long)blockOffset + blockLength > regionLength ||
            (long)offset + length > blockLength)
            throw new ArgumentOutOfRangeException(nameof(offset), "Access range is outside the shared data zone or lease.");
    }

    private bool CheckCancel(long snowflake)
    {
        if (!_cancelCache.TryGetValue(snowflake, out var evt))
        {
            if (!CrossProcessCancelToken.TryOpenGlobalEvent(snowflake, out evt))
                return false;
            _cancelCache[snowflake] = evt;
        }
        return evt!.WaitOne(0);
    }
}