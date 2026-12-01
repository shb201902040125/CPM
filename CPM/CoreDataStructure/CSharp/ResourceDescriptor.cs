using System;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace CPM.CoreDataStructure.CSharp;

[StructLayout(LayoutKind.Sequential, Size = 16)]
public unsafe struct ResourceDescriptor
{
    private const nint OffsetAddressRedirection = 0;
    private const int OffsetOccupancyCount = 8; // 修复：64位下 nint 占8字节，OccupancyCount 从偏移8开始

    private static ref int AsRefInt(void* ptr)
        => ref Unsafe.AsRef<int>(ptr);

    private static ref nint AsRefNint(void* ptr)
        => ref Unsafe.AsRef<nint>(ptr);

    public static int GetRequiredSize()
        => 16;

    public static ref ResourceDescriptor FromPointer(void* ptr)
        => ref Unsafe.AsRef<ResourceDescriptor>(ptr);

    
    public int OccupancyCount
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get
        {
            var p = (byte*)Unsafe.AsPointer(ref Unsafe.AsRef(in this));
            return Volatile.Read(ref AsRefInt(p + OffsetOccupancyCount));
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void IncrementOccupancyCount()
    {
        Interlocked.Increment(
            ref Unsafe.AsRef<int>((byte*)Unsafe.AsPointer(ref Unsafe.AsRef(in this)) + OffsetOccupancyCount));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void DecrementOccupancyCount()
    {
        ref var count = ref Unsafe.AsRef<int>(
            (byte*)Unsafe.AsPointer(ref Unsafe.AsRef(in this)) + OffsetOccupancyCount);
        while (true)
        {
            var current = Volatile.Read(ref count);
            if (current <= 0)
                throw new InvalidOperationException("Resource occupancy count cannot be negative.");
            if (Interlocked.CompareExchange(ref count, current - 1, current) == current)
                return;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal ref T GetResourceAs<T>()
    {
        // 修复：解引用存储在结构体中的指针，返回指针所指向内存的引用
        var p = (byte*)Unsafe.AsPointer(ref Unsafe.AsRef(in this)) + OffsetAddressRedirection;
        var addr = AsRefNint(p);
        return ref Unsafe.AsRef<T>((void*)addr);
    }

    internal void Redirect(void* resourcePtr,bool force)
    {
        Redirect(resourcePtr,force, TimeSpan.Zero);
    }

    internal void Redirect(void* resourcePtr, bool force, TimeSpan maxWait)
    {
        var p = (byte*)Unsafe.AsPointer(ref this) + OffsetAddressRedirection;

        if (OccupancyCount == 0 || (maxWait == TimeSpan.Zero && force))
        {
            AsRefNint(p) = (nint)resourcePtr;
            return;
        }

        var sw = Stopwatch.StartNew();
        var spinner = new SpinWait();

        while (OccupancyCount != 0)
        {
            if (sw.Elapsed >= maxWait)
            {
                if (!force)
                {
                    throw new TimeoutException(
                        "Redirect failed: occupancy count not zero within the specified timeout.");
                }
                break;
            }
            spinner.SpinOnce();
        }

        AsRefNint(p) = (nint)resourcePtr;
    }

    public void Clear()
    {
        var p = (byte*)Unsafe.AsPointer(ref this);
        AsRefNint(p + OffsetAddressRedirection) = 0;
        AsRefInt(p + OffsetOccupancyCount) = 0;
    }
}