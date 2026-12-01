using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;

namespace CPM.CoreDataStructure.CSharp;

/// <summary>
/// COW 备份管理器。位于中控侧，管理备份区的分配与数据搬运。
/// 布局：32 bytes header + Bitmap 数据（紧接 header）
/// </summary>
[StructLayout(LayoutKind.Sequential, Size = 32)]
public unsafe struct CopyOnWriteManager
{
    const int OffsetBackupZoneBase = 0;
    const int OffsetBackupZoneLength = 8;
    const int OffsetBlockSize = 16;
    const int OffsetBlockCount = 20;
    const int OffsetBitmapOffset = 24;

    private static ref nint AsRefNint(void* ptr) => ref Unsafe.AsRef<nint>(ptr);
    private static ref int AsRefInt(void* ptr) => ref Unsafe.AsRef<int>(ptr);

    public static int GetRequiredSize(int blockCount)
    {
        if (blockCount < 0) throw new ArgumentOutOfRangeException(nameof(blockCount));
        return checked(32 + BitmapManager.GetRequiredSize(blockCount));
    }

    public static ref CopyOnWriteManager FromPointer(void* ptr)
    {
        if (ptr == null) throw new ArgumentNullException(nameof(ptr));
        return ref Unsafe.AsRef<CopyOnWriteManager>(ptr);
    }

    public static void Initialize(void* ptr, byte* backupZoneBase, int backupZoneLength, int blockSize)
    {
        if (ptr == null) throw new ArgumentNullException(nameof(ptr));
        if (backupZoneBase == null && backupZoneLength != 0) throw new ArgumentNullException(nameof(backupZoneBase));
        if (backupZoneLength < 0) throw new ArgumentOutOfRangeException(nameof(backupZoneLength));
        if (blockSize <= 0) throw new ArgumentOutOfRangeException(nameof(blockSize));

        var b = (byte*)ptr;
        AsRefNint(b + OffsetBackupZoneBase) = (nint)backupZoneBase;
        AsRefInt(b + OffsetBackupZoneLength) = backupZoneLength;
        AsRefInt(b + OffsetBlockSize) = blockSize;
        int blockCount = backupZoneLength / blockSize;
        AsRefInt(b + OffsetBlockCount) = blockCount;
        AsRefInt(b + OffsetBitmapOffset) = 32;
        BitmapManager.Initialize(b + 32, blockCount);
    }

    public readonly byte* BackupZoneBase
    {
        get
        {
            var p = (byte*)Unsafe.AsPointer(ref Unsafe.AsRef(in this));
            return (byte*)AsRefNint(p + OffsetBackupZoneBase);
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

    public readonly int BlockSize
    {
        get
        {
            var p = (byte*)Unsafe.AsPointer(ref Unsafe.AsRef(in this));
            return AsRefInt(p + OffsetBlockSize);
        }
    }

    public readonly int BlockCount
    {
        get
        {
            var p = (byte*)Unsafe.AsPointer(ref Unsafe.AsRef(in this));
            return AsRefInt(p + OffsetBlockCount);
        }
    }

    private readonly BitmapManager* GetBitmap()
    {
        var p = (byte*)Unsafe.AsPointer(ref Unsafe.AsRef(in this));
        return (BitmapManager*)(p + AsRefInt(p + OffsetBitmapOffset));
    }

    public int AcquireBackupAndCopy(byte* sourceData, int length)
    {
        if (length < 0) throw new ArgumentOutOfRangeException(nameof(length));
        if (length > 0 && sourceData == null) throw new ArgumentNullException(nameof(sourceData));
        int blockSize = BlockSize;
        int blockCount = BlockCount;
        if (blockSize <= 0 || blockCount < 0) throw new InvalidOperationException("COW manager is not initialized.");
        if (length == 0) return 0;
        long blocksLong = ((long)length + blockSize - 1) / blockSize;
        if (blocksLong > blockCount) return -1;
        int blocksNeeded = (int)blocksLong;
        var bitmap = GetBitmap();

        // Search candidate starts rather than accepting the first free bit: only a full
        // contiguous run is a valid allocation.
        for (int start = 0; start <= blockCount - blocksNeeded; start++)
        {
            int acquired = 0;
            while (acquired < blocksNeeded && bitmap->Set(start + acquired)) acquired++;
            if (acquired == blocksNeeded)
            {
                int backupOffset = checked(start * blockSize);
                Unsafe.CopyBlock(BackupZoneBase + backupOffset, sourceData, (uint)length);
                return backupOffset;
            }
            for (int i = 0; i < acquired; i++) bitmap->Clear(start + i);
            start += acquired;
        }
        return -1;
    }

    public void RestoreFromBackup(byte* targetData, int backupOffset, int length)
    {
        ValidateRange(targetData, backupOffset, length);
        if (length == 0) return;
        Unsafe.CopyBlock(targetData, BackupZoneBase + backupOffset, (uint)length);
        Thread.MemoryBarrier();
    }

    public void ReleaseBackup(int backupOffset, int length)
    {
        if (backupOffset < 0) return;
        ValidateRange(null, backupOffset, length, validateTarget: false);
        int blockSize = BlockSize;
        if (length == 0) return;
        int firstBlock = backupOffset / blockSize;
        int blocksNeeded = checked((int)(((long)length + blockSize - 1) / blockSize));
        var bitmap = GetBitmap();
        for (int i = 0; i < blocksNeeded; i++) bitmap->Clear(firstBlock + i);
    }

    private readonly void ValidateRange(byte* target, int backupOffset, int length, bool validateTarget = true)
    {
        if (length < 0) throw new ArgumentOutOfRangeException(nameof(length));
        if (backupOffset < 0 || backupOffset > BackupZoneLength || length > BackupZoneLength - backupOffset)
            throw new ArgumentOutOfRangeException(nameof(backupOffset));
        if (length > 0 && validateTarget && target == null) throw new ArgumentNullException(nameof(target));
        if (BlockSize <= 0) throw new InvalidOperationException("COW manager is not initialized.");
    }
}
