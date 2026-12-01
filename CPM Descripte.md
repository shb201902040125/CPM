# CPM（Cross-Process Memory，跨进程内存）项目详细解析

## 一、项目概述

**CPM**（Cross-Process Memory）是一个基于 **C# / .NET 10（AOT 发布）** 实现的跨进程内存数据管理框架。该框架通过**共享内存 + 原生无锁数据结构**的方式，实现在多个进程之间安全、高效地共享和操作内存数据。

项目核心目标包括：
- 跨进程共享内存的布局管理与初始化
- 基于"租借（Lease）"机制的访问控制与数据一致性
- 基于"写时复制（Copy-on-Write, COW）"的故障恢复
- 跨进程的取消通信机制
- 轻量级资源代理（Resource Proxy）体系

---

## 二、项目结构

```
CPM.sln                          # Visual Studio 解决方案文件
CPM/                             # 主项目目录
├── CPM.csproj                   # 项目配置文件
├── Program.cs                   # 程序入口（演示 InstructionContainer 用法）
├── 待办.txt                     # 待办事项（当前为空）
└── CoreDataStructure/CSharp/    # 核心数据结构代码（跨进程内存相关）
    ├── LeaseType.cs             # 租借类型枚举
    ├── LeaseState.cs            # 租借生命周期状态枚举
    ├── LeaseManager.cs          # 中控租借管理器
    ├── BitmapManager.cs         # 位图管理器（无锁分配）
    ├── NativeManager.cs         # 原生内存分配辅助
    ├── ResourceProxy.cs         # 资源代理（句柄式凭证）
    ├── ResourceManager.cs       # 资源管理器（资源池）
    ├── AgentWindowLibrary.cs    # 代理窗口库（用户进程与中控交互）
    ├── CopyOnWriteManager.cs    # 写时复制（COW）备份管理器
    ├── ResourceDescriptor.cs    # 资源描述符
    ├── SharedMemoryRegion.cs    # 共享内存区域头部与布局
    ├── InstructionContainer.cs  # 指令容器（多写者并发容器）
    ├── CrossProcessCancelToken.cs # 跨进程取消令牌
    └── SharedMemoryLeaseControlBlock.cs  # 共享内存租借控制块
```

---

## 三、技术栈与关键配置

`CPM.csproj` 主要配置：

| 配置项 | 值 | 说明 |
|--------|-----|------|
| TargetFramework | `net10.0` | 目标框架 .NET 10 |
| LangVersion | `14` | C# 14 语言版本 |
| OutputType | `Exe` | 可执行程序 |
| PublishAot | `true` | 启用 Native AOT 发布 |
| AllowUnsafeBlocks | `true` | 允许不安全代码（指针操作） |
| InvariantGlobalization | `true` | 关闭国际化（减小 AOT 体积） |
| Compile Remove | `ContainerState.cs` | 排除了单独的状态文件 |

项目大量使用 `unsafe` 指针操作、`ref struct`、`Unsafe.AsRef`、`StructLayout` 等底层 C# 技术，核心目的是**在共享内存上直接操控内存布局，避免托管对象带来的不确定性**。

---

## 四、核心子系统详解

### 4.1 共享内存区域布局（SharedMemoryRegion.cs）

共享内存整片区域被划分为多个固定的逻辑区块，头部信息由 `SharedMemoryRegionHeader`（64 字节）描述。

**整体布局（从低地址到高地址）：**

```
┌───────────────────────────────────────────────┐
│  Header（64 字节）                             │
│    记录各分区偏移量、容量等信息                 │
├───────────────────────────────────────────────┤
│  Control Block Zone（租借控制块区）            │
│    maxLeaseCount × 64 字节                    │
├───────────────────────────────────────────────┤
│  Lease Bitmap（租借位图区）                   │
│    跟踪租借控制块的分配状态                    │
├───────────────────────────────────────────────┤
│  Data Zone（数据区）                          │
│    存储实际业务数据                            │
├───────────────────────────────────────────────┤
│  Backup Zone（备份区）                        │
│    与数据区等长，用于 COW 备份                 │
└───────────────────────────────────────────────┘
```

所有分区的偏移量都被 64 字节对齐（缓存行友好对齐，避免伪共享）。

`SharedMemoryRegionHeader` 字段布局（偏移量）：

| 偏移 | 字段 | 类型 | 说明 |
|------|------|------|------|
| 0 | TotalSize | int | 总大小 |
| 4 | DataZoneOffset | int | 数据区偏移 |
| 8 | DataZoneLength | int | 数据区长度 |
| 12 | ControlBlockZoneOffset | int | 控制块区偏移 |
| 16 | ControlBlockCount | int | 控制块数量 |
| 20 | BackupZoneOffset | int | 备份区偏移 |
| 24 | BackupZoneLength | int | 备份区长度 |
| 28 | LeaseBitmapOffset | int | 租借位图偏移 |
| 32 | LeaseBitmapSize | int | 租借位图大小 |
| 36-63 | Reserved | - | 预留 |

### 4.2 位图管理器（BitmapManager.cs）

`BitmapManager` 是跨进程无锁位图，**16 字节头部 + 位图数据**：

```
偏移 0  : CapacityBits（int, 容量/位数）
偏移 4  : WordCount（int, 64-bit 字数量）
偏移 8  : 预留（4 字节）
偏移 16 : 位图数据（ulong[]）
```

核心特性：
- **原子无锁操作**：`Set`/`Clear` 使用 `Interlocked.CompareExchange`（CAS）保证并发安全
- **快速分配**：`TryAcquireFirstZero` 通过 `TZCNT`（TrailingZeroCount）快速找到首个空闲位并原子占位
- **查询统计**：`CountOnes` 通过 `PopCount` 快速统计被占用的位数
- **容量校验**：所有操作均进行边界校验
- 设计为共享内存友好：可被多个进程经由 mmap 映射后直接访问

### 4.3 原生内存管理（NativeManager.cs）

提供带 **64 字节缓存行对齐**的原生内存分配：

```
原始分配：size + 64（对齐余量）+ sizeof(void*)（指针槽）
┌────────────────────────────────────┐
│ [原始指针] ← 存储于 aligned[-1]    │
├────────────────────────────────────┤
│ [aligned] ← 向上对齐到 64 字节边界 │
├────────────────────────────────────┤
│   ... 实际数据 ...（已清零）        │
└────────────────────────────────────┘
```

- 使用 `Marshal.AllocHGlobal`
- 返回地址前预留指针槽位存储原始地址，便于正确释放（虽然当前代码未提供 Free 方法）

### 4.4 租借体系（Lease System）

#### 4.4.1 租借类型（LeaseType.cs）

```csharp
enum LeaseType { Read = 0, Write = 1 }
```

- **Read**：只允许读取
- **Write**：允许读+写

#### 4.4.2 租借状态（LeaseState.cs）

```csharp
enum LeaseState { Free, Leased, CancelRequested, Recycled }
```

| 状态 | 说明 |
|------|------|
| Free | 空闲，可被分配新租借 |
| Leased | 已授予某进程，有效使用中 |
| CancelRequested | 中控已请求取消，等待持有进程处理或强制回收 |
| Recycled | 已回收，数据已从 COW 备份还原 |

#### 4.4.3 租借控制块（SharedMemoryLeaseControlBlock.cs）

每个租借控制块固定 **64 字节**，字段布局：

| 偏移 | 字段 | 类型 | 说明 |
|------|------|------|------|
| 0 | MemoryRegionId | int | 所属共享内存区域 ID |
| 4 | BlockOffset | int | 数据块在数据区中的偏移 |
| 8 | BlockLength | int | 数据块长度 |
| 12 | LeaseHolderId | int | 租借持有进程 ID |
| 16 | LeaseType | int | 租借类型 |
| 20 | State | int | 租借状态 |
| 24 | CancelTokenSnowflakeId | long | 取消令牌雪花 ID |
| 32 | BackupOffset | int | COW 备份区中的偏移 |
| 36 | TimeoutMs | int | 超时时间（毫秒） |
| 40-63 | Reserved | - | 预留 |

关键方法：
- `TryTransitionState(expected, next)`：使用 **CAS** 实现无锁状态机转换
- `Clear()`：重置控制块
- 所有 `Set` 方法使用 `Volatile` 写入保证跨进程可见性

#### 4.4.4 中控租借管理器（LeaseManager.cs）

运行于**中控进程**，负责租借生命周期的完整管理：

```
GrantLease()  ──►  请求者：租借已授予
    │
RequestCancel() ──► 发送取消信号（触发命名事件）
    │
ForceRecycle() ──► 超时强制回收，从 COW 还原数据
    │
ReleaseLease() ──► 正常归还
```

**授予租借流程（GrantLease）：**
1. 从租借位图 `TryAcquireFirstZero` 分配空闲控制块槽位
2. 若启用 COW，则从备份区分配空间并拷贝原始数据
3. 生成雪花 ID，创建跨进程取消事件
4. 设置控制块各字段（offset、length、holder、type、state、snowflake、backup、timeout）
5. 返回租借索引（句柄）

**雪花 ID 生成（GenerateSnowflakeId）：**

```
63           47           17         12         0
├─ 41 bits ──┤           ├─5 bits───┤──12bits──┤
  时间戳(x)     进程ID(5bit)   序列号(12bit)
```

- **41 bits 时间戳**：基于 2024-01-01 纪元，可用约 69 年
- **12 bits 序列号**：每毫秒 4096 个序列
- **5 bits 进程 ID**：标识产生者

### 4.5 写时复制管理器（CopyOnWriteManager.cs）

COW 机制用于在租借被强制回收（如持有进程崩溃）时**还原数据**到租借前的状态。

**布局（32 字节头部 + 位图 + 备份数据区）：**

```
偏移 0 : BackupZoneBase（nint, 8字节）—— 备份区基地址
偏移 8 : BackupZoneLength（int）           —— 备份区长度
偏移 16: BlockSize（int）                  —— 每块大小
偏移 20: BlockCount（int）                 —— 块数量
偏移 24: BitmapOffset（int）               —— 位图偏移（固定为32）
偏移 32: 位图数据
```

核心操作：
- **AcquireBackupAndCopy**：为指定长度数据在备份区分配连续块并拷贝
- **RestoreFromBackup**：从备份区还原数据到目标地址（还原后 `MemoryBarrier` 保证可见性）
- **ReleaseBackup**：释放备份区块

### 4.6 跨进程取消令牌（CrossProcessCancelToken.cs）

跨进程取消依赖 **Windows 命名事件（EventWaitHandle）** 实现：

```
共享内存中只存 SnowflakeId（long）
实际事件对象由各进程自行创建/打开
事件名称 = "Global\CPM_CANCEL_{snowflakeId}"
```

- **中控侧**：`CreateGlobalEvent` 创建命名事件，`Signal` 触发取消
- **用户侧**：`TryOpenGlobalEvent` 打开事件，`IsSignaled` 非阻塞检查

**内存布局（16 字节）：**

```
偏移 0-7 : SnowflakeId（long）
偏移 8-15 : 预留
```

这种设计天然形成跨进程的唯一对应关系：**同一个雪花 ID 在不同进程中打开的是同一个系统级命名事件**。

### 4.7 代理窗口库（AgentWindowLibrary.cs）

运行于**用户进程**，作为与中控交互的客户端 API：

**连接生命周期：**
```
Connect() ──► AllocateSpace() / Write() / Read() / Release() ──► Disconnect()
```

**Write 的写后双重校验机制（防竞态）：**
1. 写入前记录「代际标识」（SnowflakeId）
2. `Unsafe.CopyBlock` 拷贝数据到共享内存
3. `Interlocked.MemoryBarrier()` 确保写入先于校验读取执行
4. 校验：`State` 仍为 `Leased` 且 `SnowflakeId` 未变
5. 若租借被 ForceRecycle 后重新 GrantLease，SnowflakeId 会变化，此处能检测到数据可能损坏

**安全检查清单：**
- 连接状态校验（EnsureConnected）
- 写权限校验（LeaseType != Write 则拒绝）
- 持有者校验（LeaseHolderId 必须匹配）
- 状态校验（必须为 Leased）
- 取消校验（CheckCancel，非阻塞轮询命名事件）
- 边界校验（offset + length 越界拒绝）

### 4.8 指令容器（InstructionContainer.cs）

`InstructionContainer<T>` 是一个**支持多写者并发追加**的共享内存容器（类似管程/日志结构）。

**头部布局（16 字节）：**

```
偏移 0 : FixedCapacity（int）—— 固定容量
偏移 4 : Count（int）         —— 当前元素数量
偏移 8 : ActiveWriters（int） —— 当前活跃写者计数
偏移 12: State（int）         —— 容器状态
                              Open=0, Frozen=1, Disposed=2
偏移 16: 数据区（T[]）
```

**并发机制：**
- `TryAdd`：通过 `Interlocked.Increment` 分配元素索引，用 `ActiveWriters` 计数保证并发安全
- `Freeze`：通过 `CompareExchange` 将状态从 Open→Frozen，原子阻止新写入，然后**自旋等待所有活跃写者退出**（等待 `ActiveWriters == 0`），获得只读快照（`ExclusiveToken`）
- `ExclusiveToken`：只读快照，支持遍历（`AsSpan`）、下标访问（`this[index]`）、清空/重开

**状态机：**

```
Open ──Freeze()──► Frozen ──Dispose()──► Open
 │                                        │
 └─────────DisposeContainer()──────────►  Disposed（终态）
```

**Program.cs 中的演示流程：**
1. 计算 1000 个 int 元素所需内存大小
2. 分配并清零该内存
3. 初始化容器
4. 并发追加 100 个元素
5. Freeze 获取只读快照，遍历、按下标访问
6. 释放内存

### 4.9 资源代理体系（ResourceProxy / ResourceManager / ResourceDescriptor）

这是一套 **轻量级句柄式资源凭证** 体系：

#### 资源描述符（ResourceDescriptor，16 字节）

```
偏移 0-7 : AddressRedirection（nint）—— 资源实际内存地址
偏移 8-11: OccupancyCount（int）       —— 占用计数（授权数）
```

- `GetResourceAs<T>()`：解引用存储的指针，返回指向资源的强类型引用
- `Redirect()`：重新定向资源地址（带占用计数等待/强制逻辑）

#### 资源管理器（ResourceManager）

维护全局资源池：
- **描述符池**：65536 个 `ResourceDescriptor` 槽位
- **描述符位图**：跟踪描述符占用
- **代理 ID 位图**：524288 个代理 ID
- **OffsetMap**（ConcurrentDictionary+int,int）：「代理 ID → 描述符偏移」映射

`CreateProxy<T>` 流程：
1. 从描述符位图分配描述符槽位
2. 从代理 ID 位图分配代理 ID
3. 配置描述符并建立映射
4. 返回 `ResourceProxy<T>`

#### 资源代理（ResourceProxy, readonly struct）

- 只包含一个 `int value`（代理 ID），不可变、零复制代价
- `GetAuthorization()`：返回 `ref struct` 授权凭证（同步上下文专用）
- `GetAuthorizationBoxed()`：返回装箱版本（可用在 async/await 跨 await 点）

**授权凭证通过递增/递减描述符的占用计数**来锁定资源，防止使用期间被重新定向，确保资源访问安全。

---

## 五、核心设计思路总结

### 5.1 为什么使用共享内存？

跨进程数据共享的常见方案对比：

| 方案 | 优点 | 缺点 |
|------|------|------|
| 文件/Socket/IPC | 简单可靠 | 性能差，序列化开销大 |
| 数据库 | 功能强大 | 沉重，不适合高频实时数据 |
| **共享内存（本项目）** | **性能极佳，零拷贝** | 需自行管理同步与一致性 |

### 5.2 无锁设计（Lock-Free）

整个框架几乎完全避免了传统锁，采用：
- **CAS**（CompareExchange）：位图分配、状态机转换、容器元素追加
- **Interlocked 原子操作**：计数、状态切换
- **Volatile 读写**：保证跨进程/跨线程可见性
- **自旋等待（SpinWait）**：Freeze 等待活跃写者退出

### 5.3 缓存行对齐

所有共享内存结构和分区均 **64 字节对齐**，避免多个线程/进程在共享缓存行上的**伪共享**（False Sharing），显著提升并发性能。

### 5.4 安全性与一致性保障

1. **权限校验**：租借类型（读写）、持有者身份多级校验
2. **写后双重校验**：通过代际标识（雪花 ID）检测租借在写入期间是否被回收重建
3. **COW 数据还原**：强制回收时自动还原数据，防止数据半写损坏
4. **跨进程取消**：命名事件实现全进程通知
5. **占用计数锁**：资源代理保证资源不被中途重定向

### 5.5 内存布局确定性

所有结构体（Header、ControlBlock、Descriptor 等）都通过 `StructLayout` 固定内存布局，字段通过**手动偏移量**访问，**将内存布局的控制权完全掌握在代码手中**，这保证了跨进程共享时结构体布局的可预测性。

---

## 六、代码中标注的「★」关键要点

多处以 `★` 标注了关键设计：

1. **Write 写后校验**（AgentWindowLibrary.Write）
   - 记录写入前雪花 ID
   - 写入后 `MemoryBarrier` + 校验状态与雪花 ID
   - 防止「写一半被回收，又被重新授予新文档写」导致数据错误

2. **COW Restore 的可见性**（CopyOnWriteManager.RestoreFromBackup）
   - `MemoryBarrier` 确保还原后数据对所有 CPU 核心立即可见

3. **Release 清理取消事件缓存**（AgentWindowLibrary.Release）
   - 归还租借时释放关联的命名事件句柄

---

## 七、架构角色划分（中控 / 用户进程）

```
┌─────────────────────────────┐       ┌──────────────────────────────┐
│       中控进程               │       │       用户进程               │
│                             │       │                              │
│  LeaseManager               │       │  AgentWindowLibrary          │
│    - GrantLease             │       │    - AllocateSpace           │
│    - RequestCancel          │  IPC  │    - Write / Read            │
│    - ForceRecycle           │◄────►│    - Release                  │
│    - ReleaseLease           │       │                              │
│                             │       │  ResourceProxy               │
│  CopyOnWriteManager         │       │    - GetAuthorization         │
│    - 备份/还原              │       │                              │
│                             │       │  CrossProcessCancelToken     │
│  共享内存区域                │◄共享►│    - 打开命名事件检测取消      │
│  （SharedMemoryRegion）     │       │                              │
└─────────────────────────────┘       └──────────────────────────────┘
```

- **中控进程**：管理共享内存布局、租借分配/回收、COW 备份托管、取消信号发布
- **用户进程**：通过 AgentWindowLibrary 申请/使用租借空间，读写共享内存数据

---

## 八、文件逐一说明

| 文件 | 角色 | 关键职责 |
|------|------|---------|
| `Program.cs` | 入口 | 演示 InstructionContainer 用法 |
| `SharedMemoryRegion.cs` | 共享内存 | Header + 布局计算 + 初始化 |
| `SharedMemoryLeaseControlBlock.cs` | 租借控制 | 控制块布局 + 状态机 + 字段读写 |
| `LeaseManager.cs` | 中控 | 租借生命周期管理 + 雪花 ID |
| `LeaseType.cs` | 枚举 | Read/Write |
| `LeaseState.cs` | 枚举 | Free/Leased/CancelRequested/Recycled |
| `BitmapManager.cs` | 基础 | 无锁位图 CAS 分配 |
| `CopyOnWriteManager.cs` | 中控 | COW 备份分配/还原/释放 |
| `CrossProcessCancelToken.cs` | 跨进程 | 命名事件取消机制 |
| `AgentWindowLibrary.cs` | 用户进程 | 客户端 API + 写后校验 |
| `InstructionContainer.cs` | 通用 | 多写者并发容器 + 冻结快照 |
| `NativeManager.cs` | 基础 | 缓存行对齐原�t生内存分配 |
| `ResourceProxy.cs` | 资源 | 轻量句柄 + 授权凭证 |
| `ResourceManager.cs` | 资源 | 全局资源池管理 |
| `ResourceDescriptor.cs` | 资源 | 描述符 + 占用计数 + 重定向 |

---

## 九、潜在改进点 / 注意事项

1. **NativeManager 未提供 Free 方法**：`AllocZero` 虽在头部存了原始指针，但缺少对应释放接口，应补充避免内存泄漏。

2. **`ResourceDescriptor.Redirect` 注释中提到 `ResourceProxyAuthorization` 但引用不完整**：`Redirect` 中的强制等待逻辑在 `force=false` 且有占用时，可能无限等待（若 maxWait 为默认 TimeSpan.Zero）。

3. **共享内存映射（mmap）未实现**：当前代码定义了所有内存布局结构，但实际的多进程共享内存映射（如 Windows 的 `MapViewOfFile` / `MemoryMappedFile`）尚未接入，属于理论框架阶段。

4. **`GrantLease` 强制将租借类型设为 Write**：当前实现硬编码 `LeaseType.Write`，不支持只读租借。

5. **`待办.txt` 当前为空**：可在此规划后续工作。

6. **大小写 / 命名一致性**：部分文件名（`BitmapManager` 等）与内部类型名的大小写风格略有差异。

---

## 十、运行说明

**编译运行：**
```bash
dotnet build CPM.sln
dotnet run --project CPM/CPM.csproj
```

**AOT 发布：**
```bash
dotnet publish CPM/CPM.csproj -c Release
```

**运行结果预期**：程序输出容器需要的内存大小，打印 1~100 的整数（容器中追加的元素），以及按下标访问的第 13 个元素（索引 12）。

---

## 附：核心数据流示例

以下以一个「用户进程申请并写入共享数据，中控强制回收」的完整时序为例：

1. **用户**调用 `AgentWindowLibrary.AllocateSpace(leaseIndex)`（实际由中控分配）
2. **中控**`LeaseManager.GrantLease()`：分配控制块 → 可选 COW 备份 → 生成雪花 ID → 创建取消事件 → 置为 Leased
3. **用户**`Write(leaseIndex, ...)`：校验权限/状态/边界 → 拷贝数据 → `MemoryBarrier` → 写后双重校验
4. 若用户进程**崩溃**，中控超时后 `ForceRecycle(leaseIndex)`：从 COW 备份还原数据 → 释放控制块与位图 → 清理取消事件，数据恢复到租借前状态
5. 若用户正常完成，`Release(leaseIndex)` 直接释放（无 COW 还原）

---

*本文档基于对 `CPM.sln` 项目所有 `.cs` 源文件的全面分析生成，覆盖了项目结构、技术栈、核心子系统、设计思路与运行方式等维度。*
