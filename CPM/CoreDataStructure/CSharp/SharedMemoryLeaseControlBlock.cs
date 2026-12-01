using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;

namespace CPM.CoreDataStructure.CSharp;

[StructLayout(LayoutKind.Sequential, Size = 64)]
public unsafe struct SharedMemoryLeaseControlBlock
{
    const int OffsetMemoryRegionId = 0;
    const int OffsetBlockOffset = 4;
    const int OffsetBlockLength = 8;
    const int OffsetLeaseHolderId = 12;
    const int OffsetLeaseType = 16;
    const int OffsetState = 20;
    const int OffsetCancelTokenSnowflakeId = 24;
    const int OffsetBackupOffset = 32;
    const int OffsetTimeoutMs = 36;
    const int OffsetReserved = 40;

    private static ref int AsRefInt(void* ptr) => ref Unsafe.AsRef<int>(ptr);
    private static ref long AsRefLong(void* ptr) => ref Unsafe.AsRef<long>(ptr);

    public static int GetRequiredSize() => 64;

    public static ref SharedMemoryLeaseControlBlock FromPointer(void* ptr)
        => ref Unsafe.AsRef<SharedMemoryLeaseControlBlock>(ptr);

    public static void Initialize(void* ptr, int memoryRegionId, int blockOffset, int blockLength)
    {
        var b = (byte*)ptr;
        AsRefInt(b + OffsetMemoryRegionId) = memoryRegionId;
        AsRefInt(b + OffsetBlockOffset) = blockOffset;
        AsRefInt(b + OffsetBlockLength) = blockLength;
        AsRefInt(b + OffsetLeaseHolderId) = -1;
        AsRefInt(b + OffsetLeaseType) = 0;
        AsRefInt(b + OffsetState) = (int)LeaseState.Free;
        AsRefLong(b + OffsetCancelTokenSnowflakeId) = 0L;
        AsRefInt(b + OffsetBackupOffset) = -1;
        AsRefInt(b + OffsetTimeoutMs) = 5000;
        Unsafe.InitBlock(b + OffsetReserved, 0, (uint)(64 - OffsetReserved));
    }

    public readonly int MemoryRegionId
    {
        get
        {
            var p = (byte*)Unsafe.AsPointer(ref Unsafe.AsRef(in this));
            return AsRefInt(p + OffsetMemoryRegionId);
        }
    }

    public readonly int BlockOffset
    {
        get
        {
            var p = (byte*)Unsafe.AsPointer(ref Unsafe.AsRef(in this));
            return AsRefInt(p + OffsetBlockOffset);
        }
    }

    public readonly int BlockLength
    {
        get
        {
            var p = (byte*)Unsafe.AsPointer(ref Unsafe.AsRef(in this));
            return AsRefInt(p + OffsetBlockLength);
        }
    }

    public readonly int LeaseHolderId
    {
        get
        {
            var p = (byte*)Unsafe.AsPointer(ref Unsafe.AsRef(in this));
            return Volatile.Read(ref AsRefInt(p + OffsetLeaseHolderId));
        }
    }

    public readonly int LeaseType
    {
        get
        {
            var p = (byte*)Unsafe.AsPointer(ref Unsafe.AsRef(in this));
            return AsRefInt(p + OffsetLeaseType);
        }
    }

    public readonly LeaseState State
    {
        get
        {
            var p = (byte*)Unsafe.AsPointer(ref Unsafe.AsRef(in this));
            return (LeaseState)Volatile.Read(ref AsRefInt(p + OffsetState));
        }
    }

    public readonly long CancelTokenSnowflakeId
    {
        get
        {
            var p = (byte*)Unsafe.AsPointer(ref Unsafe.AsRef(in this));
            return Volatile.Read(ref AsRefLong(p + OffsetCancelTokenSnowflakeId));
        }
    }

    public readonly int BackupOffset
    {
        get
        {
            var p = (byte*)Unsafe.AsPointer(ref Unsafe.AsRef(in this));
            return AsRefInt(p + OffsetBackupOffset);
        }
    }

    public readonly int TimeoutMs
    {
        get
        {
            var p = (byte*)Unsafe.AsPointer(ref Unsafe.AsRef(in this));
            return AsRefInt(p + OffsetTimeoutMs);
        }
    }

    internal void SetBlockOffset(int offset)
    {
        var p = (byte*)Unsafe.AsPointer(ref this);
        AsRefInt(p + OffsetBlockOffset) = offset;
    }

    internal void SetBlockLength(int length)
    {
        var p = (byte*)Unsafe.AsPointer(ref this);
        AsRefInt(p + OffsetBlockLength) = length;
    }

    internal void SetLeaseHolder(int holderId)
    {
        var p = (byte*)Unsafe.AsPointer(ref this);
        Volatile.Write(ref AsRefInt(p + OffsetLeaseHolderId), holderId);
    }

    internal void SetState(LeaseState state)
    {
        var p = (byte*)Unsafe.AsPointer(ref this);
        Volatile.Write(ref AsRefInt(p + OffsetState), (int)state);
    }

    internal void SetLeaseType(int type)
    {
        var p = (byte*)Unsafe.AsPointer(ref this);
        AsRefInt(p + OffsetLeaseType) = type;
    }

    internal void SetCancelTokenSnowflakeId(long id)
    {
        var p = (byte*)Unsafe.AsPointer(ref this);
        Volatile.Write(ref AsRefLong(p + OffsetCancelTokenSnowflakeId), id);
    }

    internal void SetBackupOffset(int offset)
    {
        var p = (byte*)Unsafe.AsPointer(ref this);
        AsRefInt(p + OffsetBackupOffset) = offset;
    }

    internal void SetTimeoutMs(int ms)
    {
        var p = (byte*)Unsafe.AsPointer(ref this);
        AsRefInt(p + OffsetTimeoutMs) = ms;
    }
    
    internal bool TryTransitionState(LeaseState expected, LeaseState next)
    {
        var p = (byte*)Unsafe.AsPointer(ref this);
        ref var stateRef = ref AsRefInt(p + OffsetState);
        var previous = Interlocked.CompareExchange(
            ref stateRef, (int)next, (int)expected);
        return previous == (int)expected;
    }

    internal void Clear()
    {
        var p = (byte*)Unsafe.AsPointer(ref this);
        AsRefInt(p + OffsetLeaseHolderId) = -1;
        Volatile.Write(ref AsRefInt(p + OffsetState), (int)LeaseState.Free);
        Volatile.Write(ref AsRefLong(p + OffsetCancelTokenSnowflakeId), 0L);
        AsRefInt(p + OffsetBackupOffset) = -1;
    }
}
/*
// ========== 中控侧 ==========
public class LeaseManager
{
    public unsafe void GrantLease(
        SharedMemoryLeaseControlBlock* block,
        int regionId, int offset, int length, int holderId,
        long cancelSnowflake)
    {
        block->MemoryRegionId = regionId;
        block->BlockOffset = offset;
        block->BlockLength = length;
        block->LeaseHolderId = holderId;
        block->LeaseType = 1; // 写权限
        block->State = (int)LeaseState.Leased;
        block->CancelTokenSnowflakeId = cancelSnowflake;
        
        // 创建跨进程事件（遥控开关）
        string name = $@"Global\CPM_CANCEL_{cancelSnowflake}";
        _ = new EventWaitHandle(false, EventResetMode.ManualReset, name);
    }
    
    public void CancelLease(long cancelSnowflake)
    {
        string name = $@"Global\CPM_CANCEL_{cancelSnowflake}";
        using var evt = EventWaitHandle.OpenExisting(name);
        evt.Set(); // ★ 触发！所有等待的线程立即收到信号
    }
}

// ========== 用户程序侧 ==========
public class LeaseClient
{
    public CancellationToken BindCancelToken(long snowflakeId)
    {
        string name = $@"Global\CPM_CANCEL_{snowflakeId}";
        
        if (!EventWaitHandle.TryOpenExisting(name, out var evt))
            return CancellationToken.None; // 中控没创建？那就不用取消
            
        var cts = new CancellationTokenSource();
        
        // 后台线程盯着事件
        ThreadPool.QueueUserWorkItem(_ =>
        {
            evt.WaitOne();      // 阻塞等中控信号
            cts.Cancel();       // 通知异步操作
            evt.Dispose();
        });
        
        return cts.Token;
    }
    
    public async Task UserWorkAsync(
        byte* sharedMemory,
        SharedMemoryLeaseControlBlock* block,
        CancellationToken token)
    {
        try
        {
            for (int i = 0; i < block->BlockLength; i++)
            {
                // 每 1024 次检查一次，平衡性能与响应速度
                if ((i & 0x3FF) == 0)
                    token.ThrowIfCancellationRequested();
                
                // 实际业务：写共享内存
                sharedMemory[block->BlockOffset + i] = (byte)(i & 0xFF);
            }
            
            // 成功完成
            Interlocked.Exchange(ref block->State, (int)LeaseState.Recycled);
        }
        catch (OperationCanceledException)
        {
            // 被中控取消了！清理现场
            Interlocked.Exchange(ref block->State, (int)LeaseState.Recycled);
            throw;
        }
    }
}
 */