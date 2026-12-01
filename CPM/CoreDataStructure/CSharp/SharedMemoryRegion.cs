using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace CPM.CoreDataStructure.CSharp;

/// <summary>
/// 共享内存区域头部。描述整片共享内存的布局。
/// Size = 64 bytes
/// </summary>
[StructLayout(LayoutKind.Sequential, Size = 64)]
public unsafe struct SharedMemoryRegionHeader
{
    const int OffsetTotalSize = 0;
    const int OffsetDataZoneOffset = 4;
    const int OffsetDataZoneLength = 8;
    const int OffsetControlBlockZoneOffset = 12;
    const int OffsetControlBlockCount = 16;
    const int OffsetBackupZoneOffset = 20;
    const int OffsetBackupZoneLength = 24;
    const int OffsetLeaseBitmapOffset = 28;
    const int OffsetLeaseBitmapSize = 32;
    const int OffsetReserved = 36;

    private static ref int AsRefInt(void* ptr) => ref Unsafe.AsRef<int>(ptr);

    public static int GetRequiredSize() => 64;

    public static ref SharedMemoryRegionHeader FromPointer(void* ptr)
        => ref Unsafe.AsRef<SharedMemoryRegionHeader>(ptr);

    public static void Initialize(
        void* ptr,
        int totalSize,
        int dataZoneOffset,
        int dataZoneLength,
        int controlBlockZoneOffset,
        int controlBlockCount,
        int backupZoneOffset,
        int backupZoneLength,
        int leaseBitmapOffset,
        int leaseBitmapSize)
    {
        var b = (byte*)ptr;
        AsRefInt(b + OffsetTotalSize) = totalSize;
        AsRefInt(b + OffsetDataZoneOffset) = dataZoneOffset;
        AsRefInt(b + OffsetDataZoneLength) = dataZoneLength;
        AsRefInt(b + OffsetControlBlockZoneOffset) = controlBlockZoneOffset;
        AsRefInt(b + OffsetControlBlockCount) = controlBlockCount;
        AsRefInt(b + OffsetBackupZoneOffset) = backupZoneOffset;
        AsRefInt(b + OffsetBackupZoneLength) = backupZoneLength;
        AsRefInt(b + OffsetLeaseBitmapOffset) = leaseBitmapOffset;
        AsRefInt(b + OffsetLeaseBitmapSize) = leaseBitmapSize;
        Unsafe.InitBlock(b + OffsetReserved, 0, (uint)(64 - OffsetReserved));
    }

    public readonly int TotalSize
    {
        get
        {
            var p = (byte*)Unsafe.AsPointer(ref Unsafe.AsRef(in this));
            return AsRefInt(p + OffsetTotalSize);
        }
    }

    public readonly int DataZoneOffset
    {
        get
        {
            var p = (byte*)Unsafe.AsPointer(ref Unsafe.AsRef(in this));
            return AsRefInt(p + OffsetDataZoneOffset);
        }
    }

    public readonly int DataZoneLength
    {
        get
        {
            var p = (byte*)Unsafe.AsPointer(ref Unsafe.AsRef(in this));
            return AsRefInt(p + OffsetDataZoneLength);
        }
    }

    public readonly int ControlBlockZoneOffset
    {
        get
        {
            var p = (byte*)Unsafe.AsPointer(ref Unsafe.AsRef(in this));
            return AsRefInt(p + OffsetControlBlockZoneOffset);
        }
    }

    public readonly int ControlBlockCount
    {
        get
        {
            var p = (byte*)Unsafe.AsPointer(ref Unsafe.AsRef(in this));
            return AsRefInt(p + OffsetControlBlockCount);
        }
    }

    public readonly int BackupZoneOffset
    {
        get
        {
            var p = (byte*)Unsafe.AsPointer(ref Unsafe.AsRef(in this));
            return AsRefInt(p + OffsetBackupZoneOffset);
        }
    }

    public readonly int BackupZoneLength
    {
        get
        {
            var p = (byte*)Unsafe.AsPointer(ref Unsafe.AsRef(in this));
            return AsRefInt(p + OffsetBackupZoneLength);
        }
    }

    public readonly int LeaseBitmapOffset
    {
        get
        {
            var p = (byte*)Unsafe.AsPointer(ref Unsafe.AsRef(in this));
            return AsRefInt(p + OffsetLeaseBitmapOffset);
        }
    }

    public readonly int LeaseBitmapSize
    {
        get
        {
            var p = (byte*)Unsafe.AsPointer(ref Unsafe.AsRef(in this));
            return AsRefInt(p + OffsetLeaseBitmapSize);
        }
    }
}

/// <summary>
/// 共享内存区域管理器。负责整片共享内存的初始化和布局计算。
/// </summary>
public static unsafe class SharedMemoryRegion
{
    public static int CalculateRequiredSize(int dataZoneLength, int maxLeaseCount)
    {
        if (dataZoneLength < 0) throw new ArgumentOutOfRangeException(nameof(dataZoneLength));
        if (maxLeaseCount < 0) throw new ArgumentOutOfRangeException(nameof(maxLeaseCount));
        checked
        {
            long headerSize = 64;
            long controlBlockSize = (long)maxLeaseCount * 64;
            long bitmapSize = BitmapManager.GetRequiredSize(maxLeaseCount);
        
            long h = AlignUpLong(headerSize, 64);
            long c = AlignUpLong(controlBlockSize, 64);
            long b = AlignUpLong(bitmapSize, 64);
            long d = AlignUpLong(dataZoneLength, 64);
        
            // header + control blocks + bitmap + data zone + backup zone
            long total = h + c + b + d + d;
        
            if (total > int.MaxValue)
                throw new OverflowException(
                    $"Required shared memory size ({total}) exceeds int.MaxValue.");
                
            return (int)total;
        }
    }

    private static long AlignUpLong(long value, int alignment)
    {
        return (value + alignment - 1) & ~(alignment - 1L);
    }

    public static void InitializeLayout(void* basePtr, int totalSize, int dataZoneLength, int maxLeaseCount)
    {
        if (basePtr == null) throw new ArgumentNullException(nameof(basePtr));
        int requiredSize = CalculateRequiredSize(dataZoneLength, maxLeaseCount);
        if (totalSize < requiredSize) throw new ArgumentOutOfRangeException(nameof(totalSize), "Memory region is smaller than the required layout.");
        int headerSize = 64;
        int controlBlockSize = checked(maxLeaseCount * 64);
        int bitmapSize = BitmapManager.GetRequiredSize(maxLeaseCount);

        headerSize = AlignUp(headerSize, 64);
        controlBlockSize = AlignUp(controlBlockSize, 64);
        bitmapSize = AlignUp(bitmapSize, 64);
        dataZoneLength = AlignUp(dataZoneLength, 64);

        int dataZoneOffset = headerSize + controlBlockSize + bitmapSize;
        int backupZoneOffset = dataZoneOffset + dataZoneLength;

        SharedMemoryRegionHeader.Initialize(
            basePtr,
            totalSize,
            dataZoneOffset,
            dataZoneLength,
            headerSize,
            maxLeaseCount,
            backupZoneOffset,
            dataZoneLength,
            headerSize + controlBlockSize,
            bitmapSize);

        var header = SharedMemoryRegionHeader.FromPointer(basePtr);
        for (int i = 0; i < maxLeaseCount; i++)
        {
            var cbPtr = (byte*)basePtr + header.ControlBlockZoneOffset + i * 64;
            SharedMemoryLeaseControlBlock.Initialize(cbPtr, 0, 0, 0);
        }

        var bitmapPtr = (byte*)basePtr + header.LeaseBitmapOffset;
        BitmapManager.Initialize(bitmapPtr, maxLeaseCount);
    }

    private static int AlignUp(int value, int alignment)
    {
        return checked((value + alignment - 1) & ~(alignment - 1));
    }
}