using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;

namespace CPM.CoreDataStructure.CSharp;

/// <summary>
/// 跨进程取消令牌（CrossProcessCancelToken）。
///
/// CPM 跨进程取消依赖操作系统命名事件（EventWaitHandle）实现：
///   - 中控进程：根据 SnowflakeId 创建命名事件，并可通过 <see cref="Signal"/> 发起取消。
///   - 用户进程：根据同一 SnowflakeId 打开该命名事件，用于检测取消信号。
///
/// 共享内存中仅存储 SnowflakeId，实际事件对象由各进程自行创建/打开，
/// 事件名称由 SnowflakeId 拼接得到，从而天然形成跨进程的唯一对应关系。
///
/// 内存布局（共 16 字节）：
///   [0..7]   SnowflakeId（long）—— 取消令牌的全局唯一标识
///   [8..15]  预留（padding）
/// </summary>
[StructLayout(LayoutKind.Sequential, Size = 16)]
public unsafe struct CrossProcessCancelToken
{
    // 头部字段偏移量
    const int OffsetSnowflakeId = 0;   // 雪花 ID（long, 8字节）

    /// <summary>将任意指针安全地重新解释为 long 引用。</summary>
    private static ref long AsRefLong(void* ptr) => ref Unsafe.AsRef<long>(ptr);

    /// <summary>本结构体所需的内存大小（字节）。</summary>
    public static int GetRequiredSize() => 16;

    /// <summary>从内存指针获取可用的令牌实例。</summary>
    public static ref CrossProcessCancelToken FromPointer(void* ptr)
        => ref Unsafe.AsRef<CrossProcessCancelToken>(ptr);

    /// <summary>在指定指针处初始化令牌并写入 SnowflakeId。</summary>
    public static void Initialize(void* ptr, long snowflakeId)
    {
        var b = (byte*)ptr;
        Volatile.Write(ref AsRefLong(b + OffsetSnowflakeId), snowflakeId);
    }

    /// <summary>当前令牌的 SnowflakeId。</summary>
    public readonly long SnowflakeId
    {
        get
        {
            var p = (byte*)Unsafe.AsPointer(ref Unsafe.AsRef(in this));
            return Volatile.Read(ref AsRefLong(p + OffsetSnowflakeId));
        }
    }

    /// <summary>
    /// 中控侧：根据 SnowflakeId 创建跨进程命名事件（初始为未触发状态）。
    /// </summary>
    /// <param name="snowflakeId">取消令牌的全局唯一标识。</param>
    /// <returns>新建的 ManualReset 事件句柄。</returns>
    public static EventWaitHandle CreateGlobalEvent(long snowflakeId)
    {
        string name = $@"Global\CPM_CANCEL_{snowflakeId}";
        return new EventWaitHandle(initialState: false, mode: EventResetMode.ManualReset, name: name);
    }

    /// <summary>
    /// 用户侧：尝试打开中控已创建的命名事件。
    /// </summary>
    /// <param name="snowflakeId">取消令牌的全局唯一标识。</param>
    /// <param name="handle">输出参数：打开的事件句柄；不存在时为 null。</param>
    /// <returns>true 表示成功打开。</returns>
    public static bool TryOpenGlobalEvent(long snowflakeId, out EventWaitHandle? handle)
    {
        string name = $@"Global\CPM_CANCEL_{snowflakeId}";
        return EventWaitHandle.TryOpenExisting(name, out handle);
    }

    /// <summary>
    /// 中控侧：触发取消信号，唤醒所有等待该事件的用户进程。
    /// </summary>
    /// <param name="snowflakeId">取消令牌的全局唯一标识。</param>
    public static void Signal(long snowflakeId)
    {
        string name = $@"Global\CPM_CANCEL_{snowflakeId}";
        try
        {
            using var evt = EventWaitHandle.OpenExisting(name);
            evt.Set();
        }
        catch (WaitHandleCannotBeOpenedException)
        {
            // 事件不存在（可能已被释放），忽略
        }
    }

    /// <summary>
    /// 用户侧：非阻塞检查取消信号是否已被触发。
    /// </summary>
    /// <param name="snowflakeId">取消令牌的全局唯一标识。</param>
    /// <returns>true 表示已被取消。</returns>
    public static bool IsSignaled(long snowflakeId)
    {
        string name = $@"Global\CPM_CANCEL_{snowflakeId}";
        try
        {
            using var evt = EventWaitHandle.OpenExisting(name);
            return evt.WaitOne(0);
        }
        catch (WaitHandleCannotBeOpenedException)
        {
            return false;
        }
    }
}