namespace CPM.CoreDataStructure.CSharp;

/// <summary>
/// 租借生命周期状态（LeaseState）。
///
/// 描述一个租借控制块在整个生命周期中所处的状态。
/// 状态转换由中控进程通过原子操作（Interlocked）驱动，确保跨进程的一致性与可见性。
/// </summary>
public enum LeaseState : int
{
    /// <summary>
    /// 空闲：控制块未被使用，可以分配给新的租借请求。
    /// </summary>
    Free = 0,

    /// <summary>
    /// 已租借：租借已被授予某个持有进程，处于有效使用状态。
    /// </summary>
    Leased = 1,

    /// <summary>
    /// 已请求取消：中控已发出取消请求，正等待持有进程处理或强制回收。
    /// </summary>
    CancelRequested = 2,

    /// <summary>
    /// 已回收：租借已被回收，数据已经从 COW 备份还原（如适用）。
    /// </summary>
    Recycled = 3
}