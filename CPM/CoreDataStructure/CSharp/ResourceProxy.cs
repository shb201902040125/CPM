using System.Runtime.CompilerServices;

namespace CPM.CoreDataStructure.CSharp;

        /// <summary>
/// 资源代理（ResourceProxy&lt;T&gt;）。
///
/// 一种轻量级的"句柄"式资源凭证。代理本身不直接持有资源，而是持有一个
/// 代理 ID，通过该 ID 可以在全局 <see cref="ResourceManager"/> 中定位到
/// 对应的 <see cref="ResourceDescriptor"/>，进而访问实际的资源内存。
///
/// 代理是不可变（readonly）的、以值方式存储，复制归零扩展成本极低。
/// 若要实际访问资源，需通过 <see cref="GetAuthorization"/> 获取授权凭证。
        /// </summary>
/// <typeparam name="T">资源类型（非托管）。</typeparam>
/// <param name="value">代理 ID。</param>
public readonly unsafe struct ResourceProxy<T>(int value)
        {
    /// <summary>
    /// 获取一个可在同步上下文中使用的资源授权凭证。
    ///
    /// 授权凭证会递增底层描述符的占用计数，确保在使用期间资源不会被
    /// 重新定向。调用方在使用完毕后必须调用 Dispose 释放。
    /// </summary>
    /// <returns>资源授权凭证。</returns>
    /// <exception cref="InvalidOperationException">代理无效或已被释放时抛出。</exception>
    public ResourceProxyAuthorization<T> GetAuthorization()
{
        var descriptor = ResourceManager.AcquireDescriptor(value);
        if (descriptor == null)
            throw new InvalidOperationException(
                $"Resource proxy {value} is invalid or has been disposed.");
        return new ResourceProxyAuthorization<T>(descriptor, alreadyAcquired: true);
    }

    /// <summary>
    /// 获取一个可在异步上下文中使用的装箱式资源授权凭证。
    ///
    /// 与 <see cref="GetAuthorization"/> 的不同之处在于返回值是引用类型
    /// （装箱），适合在 async/await 中跨 await 点安全持有。
    /// </summary>
    /// <returns>装箱式资源授权凭证。</returns>
    /// <exception cref="InvalidOperationException">代理无效或已被释放时抛出。</exception>
    public ResourceProxyAuthorizationBox<T> GetAuthorizationBoxed()
    {
        var descriptor = ResourceManager.AcquireDescriptor(value);
        if (descriptor == null)
            throw new InvalidOperationException(
                $"Resource proxy {value} is invalid or has been disposed.");
        return new ResourceProxyAuthorizationBox<T>(descriptor, alreadyAcquired: true);
    }
}
    
/// <summary>
/// 资源授权凭证（ref struct 版本）。
///
/// 通过递增底层描述符的占用计数来锁定资源，防止使用时被重新定向。
/// 由于是 ref struct，只能运行在栈上（同步上下文），使用后必须 Dispose。
/// </summary>
/// <typeparam name="T">资源类型（非托管）。</typeparam>
internal sealed unsafe class ResourceAuthorizationLease
{
    private ResourceDescriptor* _descriptor;
    private int _disposed;

    internal ResourceAuthorizationLease(ResourceDescriptor* descriptor, bool alreadyAcquired = false)
    {
        if (!alreadyAcquired)
            descriptor->IncrementOccupancyCount();
        _descriptor = descriptor;
    }

    internal ResourceDescriptor* GetDescriptor()
    {
        if (Volatile.Read(ref _disposed) != 0)
            throw new ObjectDisposedException(nameof(ResourceProxyAuthorization<>));
        return _descriptor;
    }

    internal void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        var descriptor = _descriptor;
        _descriptor = null;
        descriptor->DecrementOccupancyCount();
    }
}

public unsafe ref struct ResourceProxyAuthorization<T> : IDisposable
    {
    private readonly ResourceAuthorizationLease _lease;

    /// <summary>初始化授权凭证并递增描述符的占用计数。</summary>
    internal ResourceProxyAuthorization(ResourceDescriptor* descriptor, bool alreadyAcquired = false)
        => _lease = new ResourceAuthorizationLease(descriptor, alreadyAcquired);
    
    /// <summary>
    /// 获取实际资源内存的强类型引用。
    /// </summary>
    /// <returns>对资源内存中 T 类型值的引用。</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal ref T GetValue()
    {
        return ref _lease.GetDescriptor()->GetResourceAs<T>();
    }

    /// <summary>释放授权凭证并递减占用计数。</summary>
    public void Dispose() => _lease.Dispose();
}

/// <summary>
/// 资源授权凭证（装箱版本）。
///
/// 与 <see cref="ResourceProxyAuthorization{T}"/> 功能相同，但为引用类型，
/// 允许在异步上下文中跨 await 点安全持有。
/// </summary>
/// <typeparam name="T">资源类型（非托管）。</typeparam>
public sealed unsafe class ResourceProxyAuthorizationBox<T> : IDisposable
{
    private readonly ResourceAuthorizationLease _lease;

    /// <summary>初始化授权凭证并递增描述符的占用计数。</summary>
    internal ResourceProxyAuthorizationBox(ResourceDescriptor* descriptor, bool alreadyAcquired = false)
        => _lease = new ResourceAuthorizationLease(descriptor, alreadyAcquired);

    /// <summary>获取实际资源内存的强类型引用。</summary>
    public ref T GetValue() => ref _lease.GetDescriptor()->GetResourceAs<T>();

    /// <summary>释放授权凭证并递减占用计数。</summary>
    public void Dispose() => _lease.Dispose();
}
