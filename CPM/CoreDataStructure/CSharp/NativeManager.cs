using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace CPM.CoreDataStructure.CSharp;

/// <summary>
/// 原生内存管理辅助类。
///
/// 提供带对齐要求的原生内存分配，目前用于分配缓存友好型（cache-line aligned）
/// 的共享数据结构。分配返回的内存带有对齐保证，且可通过 Free 正确释放。
/// </summary>
public static class NativeManager
{
    /// <summary>
    /// 分配指定大小的原生内存，并将其清零。
    ///
    /// 分配的内存会在地址前预留一个指针槽位，用于存储原始分配地址（供释放使用），
    /// 并将返回地址向上对齐到 64 字节边界。
    /// </summary>
    /// <param name="size">所需内存大小（字节），必须大于 0。</param>
    /// <returns>对齐后的内存起始地址。</returns>
    /// <exception cref="ArgumentOutOfRangeException">size 不大于 0 时抛出。</exception>
    public static unsafe void* AllocZero(int size)
    {
        if (size <= 0)
            throw new ArgumentOutOfRangeException(nameof(size));
    
        // 多分配 64 字节用于对齐 + sizeof(void*) 存储原始指针。
        // checked 防止 size 接近 int.MaxValue 时溢出并导致缓冲区过小。
        var allocationSize = checked(size + 64 + sizeof(void*));
        var raw = (byte*)Marshal.AllocHGlobal(allocationSize);
        var aligned = (byte*)(((nuint)(raw + sizeof(void*)) + 63) & ~63UL);
    
        // 在头部存储原始指针，便于后续释放
        ((void**)aligned)[-1] = raw;
    
        Unsafe.InitBlock(aligned, 0, (uint)size);
        return aligned;
    }

    /// <summary>释放由 <see cref="AllocZero"/> 返回的对齐原生内存。</summary>
    public static unsafe void Free(void* aligned)
    {
        if (aligned == null)
            return;

        var slot = (void**)aligned - 1;
        var raw = *slot;
        if (raw == null)
            throw new ArgumentException("Pointer was not allocated by NativeManager or was already freed.", nameof(aligned));

        *slot = null;
        Marshal.FreeHGlobal((nint)raw);
    }
}