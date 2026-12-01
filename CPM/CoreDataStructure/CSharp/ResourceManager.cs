using System.Collections.Concurrent;
using System.Runtime.CompilerServices;

namespace CPM.CoreDataStructure.CSharp;

/// <summary>
/// 资源管理器（ResourceManager）。
///
/// 为"资源代理（ResourceProxy）"体系提供全局的资源池管理：
///   1. 维护一块由描述符（ResourceDescriptor）构成的固定池（65536 个槽位）。
///   2. 维护两块位图：一块跟踪描述符槽位的占用，另一块跟踪代理 ID 的占用。
///   3. 提供"代理 ID → 描述符偏移"的映射，使代理可以快速定位其底层描述符。
///
/// 分配操作基于位图的原子 CAS，可安全并发调用。
/// </summary>
public static class ResourceManager
{
    // 代理 ID → 描述符在池中的偏移
    private static readonly ConcurrentDictionary<int, int> OffsetMap = [];
    private static unsafe ResourceDescriptor* _descriptorStartPtr;      // 描述符池起始指针
    
    // 保存原始指针，避免 BitmapManager 被复制后 Words 属性偏移错误
    private static unsafe BitmapManager* _descriptorIdHelper;   // 描述符槽位分配位图
    private static unsafe BitmapManager* _proxyIdHelper;        // 代理 ID 分配位图
    private static readonly object InitLock = new();
    private static int _initialized;

    /// <summary>
    /// 初始化资源管理器：分配描述符池以及两块分配位图。
    /// 必须在任何资源操作之前调用一次。
    /// </summary>
    internal static unsafe void Init()
    {
        lock (InitLock)
        {
            if (Volatile.Read(ref _initialized) != 0)
                return;

            ResourceDescriptor* descriptors = null;
            BitmapManager* descriptorIds = null;
            BitmapManager* proxyIds = null;
            try
            {
                descriptors = (ResourceDescriptor*)NativeManager.AllocZero(checked(sizeof(ResourceDescriptor) * 65536));
                descriptorIds = (BitmapManager*)NativeManager.AllocZero(BitmapManager.GetRequiredSize(65536));
                BitmapManager.Initialize(descriptorIds, 65536);
                proxyIds = (BitmapManager*)NativeManager.AllocZero(BitmapManager.GetRequiredSize(524288));
                BitmapManager.Initialize(proxyIds, 524288);

                _descriptorStartPtr = descriptors;
                _descriptorIdHelper = descriptorIds;
                _proxyIdHelper = proxyIds;
                Volatile.Write(ref _initialized, 1);
            }
            catch
            {
                NativeManager.Free(proxyIds);
                NativeManager.Free(descriptorIds);
                NativeManager.Free(descriptors);
                throw;
            }
        }
    }

    /// <summary>原子获取描述符并增加占用数，防止与代理释放竞争。</summary>
    public static unsafe ResourceDescriptor* AcquireDescriptor(int resourceProxy)
    {
        EnsureInitialized();
        lock (InitLock)
        {
            if (!OffsetMap.TryGetValue(resourceProxy, out var activeOffset))
                return null;
            var active = _descriptorStartPtr + activeOffset;
            active->IncrementOccupancyCount();
            return active;
        }
    }

    public static unsafe ResourceDescriptor* GetDescriptor(int resourceProxy)
    {
        EnsureInitialized();
        if (!OffsetMap.TryGetValue(resourceProxy, out var offset))
        {
            return null; // 返回 null 而非首地址，避免野指针访问
        }
        return _descriptorStartPtr + offset;
    }

    /// <summary>
    /// 创建一个新的资源代理。
    ///
    /// 会从描述符池和代理 ID 池中各分配一个槽位，并在描述符中记录资源地址。
    /// 若任一池耗尽则抛出异常；若代理 ID 分配失败会回滚已分配的描述符槽位。
    /// </summary>
    /// <typeparam name="T">资源类型（非托管）。</typeparam>
    /// <param name="resource">资源内存地址。</param>
    /// <returns>配置好的资源代理。</returns>
    /// <exception cref="InvalidOperationException">资源描述符池或代理 ID 池耗尽时抛出。</exception>
    public static unsafe ResourceProxy<T> CreateProxy<T>(void* resource)
    {
        EnsureInitialized();
        if (resource == null)
            throw new ArgumentNullException(nameof(resource));

        int offset;
        lock (InitLock)
        {
            if (!_descriptorIdHelper->TryAcquireFirstZero(out offset) || offset < 0)
                throw new InvalidOperationException("Descriptor ID pool exhausted.");
        }

        var proxyId = -1;
        var proxyAllocated = false;
        try
        {
            if (!_proxyIdHelper->TryAcquireFirstZero(out proxyId) || proxyId < 0)
                throw new InvalidOperationException("Proxy ID pool exhausted.");
            proxyAllocated = true;

            var descriptor = ResourceDescriptor.FromPointer(_descriptorStartPtr + offset);
            descriptor.Redirect(resource, force: false);
            lock (InitLock)
            {
                if (!OffsetMap.TryAdd(proxyId, offset))
                    throw new InvalidOperationException("Proxy ID collision.");
            }
            return new ResourceProxy<T>(proxyId);
        }
        catch
        {
            if (proxyAllocated)
                _proxyIdHelper->Clear(proxyId);
            _descriptorIdHelper->Clear(offset);
            throw;
        }
    }

    /// <summary>释放代理槽位及其描述符；调用方必须先释放所有授权凭证。</summary>
    public static unsafe bool ReleaseProxy(int proxyId)
    {
        EnsureInitialized();
        lock (InitLock)
        {
            if (!OffsetMap.TryGetValue(proxyId, out var offset))
                return false;

            var descriptor = ResourceDescriptor.FromPointer(_descriptorStartPtr + offset);
            if (descriptor.OccupancyCount != 0)
                throw new InvalidOperationException("Cannot release a proxy while authorizations are active.");

            OffsetMap.TryRemove(proxyId, out _);
            descriptor.Clear();
            _descriptorIdHelper->Clear(offset);
            _proxyIdHelper->Clear(proxyId);
            return true;
        }
    }

    private static void EnsureInitialized()
    {
        if (Volatile.Read(ref _initialized) == 0)
            throw new InvalidOperationException("ResourceManager.Init() must complete before use.");
    }
}
