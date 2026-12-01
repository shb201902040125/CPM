using System.Runtime.InteropServices;
using CPM.CoreDataStructure.CSharp;

// ============================================================
// CPM（Cross-Process Memory，跨进程内存）演示程序。
//
// 本程序提供 CPM 功能验证原型：默认验证多写者容器；--lease 验证
// 共享内存布局、租借授予、客户端读写与中控释放流程（单进程映射模拟）。
// 该模式还不是 OS 级共享内存/IPC 的跨进程端到端测试。
// ============================================================
namespace CPM;

public class  Program
{
	public static void Main(string[] args)
	{
        if (args.Length > 0 && args[0] == "--lease")
        {
            RunLeasePrototype();
            return;
        }
        if (args.Length == 2 && args[0] == "--ipc-child")
        {
            RunSharedMemoryChild(args[1]);
            return;
        }
        if (args.Length == 2 && args[0] == "--id-child")
        {
            WriteGeneratedId(args[1]);
            return;
        }
        if (args.Length == 3 && args[0] == "--id-repeat-child")
        {
            WriteGeneratedIds(args[1], int.Parse(args[2], System.Globalization.CultureInfo.InvariantCulture));
            return;
        }
        if (args.Length == 2 && args[0] == "--ipc-test")
        {
            RunSharedMemoryParent(args[1]);
            return;
        }
        if (args.Length == 3 && args[0] == "--cpm-ipc-child")
        {
            RunCpmSharedMemoryChild(args[1], args[2]);
            return;
        }
        if (args.Length == 2 && args[0] == "--crash-demo")
        {
            RunContainerCrashDemo(int.Parse(args[1], System.Globalization.CultureInfo.InvariantCulture));
            return;
        }
        if (args.Length == 2 && args[0] == "--cpm-ipc-test")
        {
            RunCpmSharedMemoryParent(args[1]);
            return;
        }
        if (args.Length == 3 && args[0] == "--ids-test")
        {
            RunIdsCrossProcessTest(args[1], int.Parse(args[2]));
            return;
        }

        RunContainerPrototype();
	}

    private static unsafe void RunCpmSharedMemoryChild(string mapName, string readySignalName)
    {
        using var map = System.IO.MemoryMappedFiles.MemoryMappedFile.OpenExisting(mapName);
        using var view = map.CreateViewAccessor(0, 0, System.IO.MemoryMappedFiles.MemoryMappedFileAccess.ReadWrite);
        byte* pointer = null;
        view.SafeMemoryMappedViewHandle.AcquirePointer(ref pointer);
        try
        {
            pointer += view.PointerOffset;
            using var client = new AgentWindowLibrary();
            client.Connect(pointer, Environment.ProcessId);
            using var ready = System.Threading.EventWaitHandle.OpenExisting(readySignalName + "_READY");
            using var leaseReady = System.Threading.EventWaitHandle.OpenExisting(readySignalName + "_LEASE");
            ready.Set();
            leaseReady.WaitOne();
            var header = (SharedMemoryRegionHeader*)pointer;
            var blocks = (BitmapManager*)(pointer + header->LeaseBitmapOffset);
            if (!blocks->TryAcquireFirstZero(out int leaseIndex))
                throw new InvalidOperationException("No shared-memory lease available to child process.");
            try
            {
                var block = (SharedMemoryLeaseControlBlock*)(pointer + header->ControlBlockZoneOffset + leaseIndex * 64);
                block->SetBlockOffset(256);
                block->SetBlockLength(16);
                block->SetLeaseHolder(Environment.ProcessId);
                block->SetLeaseType((int)LeaseType.Write);
                block->SetCancelTokenSnowflakeId(1);
                block->SetState(LeaseState.Leased);
                byte[] payload = { 81, 82, 83, 84 };
                client.Write(leaseIndex, 0, payload);
                Span<byte> readback = stackalloc byte[4];
                client.Read(leaseIndex, 0, readback);
                if (!readback.SequenceEqual(payload))
                    throw new InvalidOperationException("Child CPM lease readback mismatch.");
                block->Clear();
                blocks->Clear(leaseIndex);
            }
            catch
            {
                if (leaseIndex >= 0 && leaseIndex < header->ControlBlockCount)
                {
                    ((SharedMemoryLeaseControlBlock*)(pointer + header->ControlBlockZoneOffset + leaseIndex * 64))->Clear();
                    blocks->Clear(leaseIndex);
                }
                throw;
            }
            Console.WriteLine("Child CPM lease write/read passed.");
        }
        finally
        {
            pointer -= view.PointerOffset;
            view.SafeMemoryMappedViewHandle.ReleasePointer();
        }
    }

    private static unsafe void RunCpmSharedMemoryParent(string executablePath)
    {
        const int dataLength = 4096;
        const int leaseCount = 8;
        int totalSize = SharedMemoryRegion.CalculateRequiredSize(dataLength, leaseCount);
        string mapName = "Local\\CPM_REGION_TEST_" + Guid.NewGuid().ToString("N");
        using var map = System.IO.MemoryMappedFiles.MemoryMappedFile.CreateNew(mapName, totalSize);
        using var view = map.CreateViewAccessor(0, totalSize, System.IO.MemoryMappedFiles.MemoryMappedFileAccess.ReadWrite);
        byte* pointer = null;
        byte* cowStorage = null;
        view.SafeMemoryMappedViewHandle.AcquirePointer(ref pointer);
        try
        {
            pointer += view.PointerOffset;
            SharedMemoryRegion.InitializeLayout(pointer, totalSize, dataLength, leaseCount);
            var header = (SharedMemoryRegionHeader*)pointer;
            int cowSize = CopyOnWriteManager.GetRequiredSize(dataLength);
            cowStorage = (byte*)NativeMemory.AllocZeroed((nuint)cowSize);
            CopyOnWriteManager.Initialize(cowStorage, pointer + header->BackupZoneOffset, dataLength, 64);
            var manager = new LeaseManager(pointer, (CopyOnWriteManager*)cowStorage);
            string handshakeName = "Local\\CPM_IPC_" + Guid.NewGuid().ToString("N");
            using var childReady = new EventWaitHandle(false, EventResetMode.ManualReset, handshakeName + "_READY");
            using var leaseReady = new EventWaitHandle(false, EventResetMode.ManualReset, handshakeName + "_LEASE");
            using var child = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = executablePath,
                UseShellExecute = false,
                ArgumentList = { "--cpm-ipc-child", mapName, handshakeName }
            }) ?? throw new InvalidOperationException("Could not start CPM shared-memory child process.");
            if (!childReady.WaitOne(TimeSpan.FromSeconds(15)))
                throw new TimeoutException("CPM shared-memory child did not become ready.");
            int index = manager.GrantLease(child.Id, 256, 16, false, leaseType: LeaseType.Write);
            leaseReady.Set();
            child.WaitForExit();
            if (child.ExitCode != 0) throw new InvalidOperationException($"CPM child process failed with exit {child.ExitCode}.");
            byte* data = pointer + header->DataZoneOffset + 256;
            if (data[0] != 81 || data[1] != 82 || data[2] != 83 || data[3] != 84)
                throw new InvalidOperationException("Parent did not observe child's shared-memory write.");
            manager.ReleaseLease(index);
            Console.WriteLine("CPM OS-level cross-process lease test passed.");
        }
        finally
        {
            pointer -= view.PointerOffset;
            view.SafeMemoryMappedViewHandle.ReleasePointer();
            if (cowStorage != null) NativeMemory.Free(cowStorage);
        }
    }

    private static void RunSharedMemoryChild(string mapName)
    {
        using var map = System.IO.MemoryMappedFiles.MemoryMappedFile.OpenExisting(mapName);
        using var view = map.CreateViewAccessor(0, 4096, System.IO.MemoryMappedFiles.MemoryMappedFileAccess.ReadWrite);
        long value = view.ReadInt64(0);
        view.Write(0, value + 1);
        view.Flush();
        Console.WriteLine($"child observed {value}, wrote {value + 1}");
    }

    private static void RunSharedMemoryParent(string executablePath)
    {
        string name = "Local\\CPM_TEST_" + Guid.NewGuid().ToString("N");
        using var map = System.IO.MemoryMappedFiles.MemoryMappedFile.CreateNew(name, 4096);
        using var view = map.CreateViewAccessor(0, 4096);
        view.Write(0, 12345L);
        view.Flush();

        using var child = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
        {
            FileName = executablePath,
            UseShellExecute = false,
            ArgumentList = { "--ipc-child", name }
        }) ?? throw new InvalidOperationException("Could not start child test process.");
        child.WaitForExit();
        long actual = view.ReadInt64(0);
        if (child.ExitCode != 0 || actual != 12346)
            throw new InvalidOperationException($"Cross-process shared-memory test failed: exit={child.ExitCode}, value={actual}.");
        Console.WriteLine($"Cross-process shared-memory test passed; parent observed {actual}.");
    }

    private static unsafe void WriteGeneratedId(string outputPath)
    {
        int totalSize = SharedMemoryRegion.CalculateRequiredSize(64, 1);
        byte* region = null;
        byte* cowStorage = null;
        try
        {
            region = (byte*)NativeMemory.AllocZeroed((nuint)totalSize);
            int cowSize = CopyOnWriteManager.GetRequiredSize(64);
            cowStorage = (byte*)NativeMemory.AllocZeroed((nuint)cowSize);
            SharedMemoryRegion.InitializeLayout(region, totalSize, 64, 1);
            var header = (SharedMemoryRegionHeader*)region;
            CopyOnWriteManager.Initialize(cowStorage, region + header->BackupZoneOffset, 64, 64);
            var manager = new LeaseManager(region, (CopyOnWriteManager*)cowStorage);
            int index = manager.GrantLease(Environment.ProcessId, 0, 1, false);
            manager.ReleaseLease(index);
            System.IO.File.WriteAllText(outputPath, LeaseManagerTestHook.LastGeneratedId.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }
        finally
        {
            if (cowStorage != null) NativeMemory.Free(cowStorage);
            if (region != null) NativeMemory.Free(region);
        }
    }

    private static unsafe void WriteGeneratedIds(string outputPath, int count)
    {
        if (count <= 0 || count > 100_000) throw new ArgumentOutOfRangeException(nameof(count));
        int totalSize = SharedMemoryRegion.CalculateRequiredSize(64, 1);
        byte* region = (byte*)NativeMemory.AllocZeroed((nuint)totalSize);
        byte* cowStorage = null;
        try
        {
            int cowSize = CopyOnWriteManager.GetRequiredSize(64);
            cowStorage = (byte*)NativeMemory.AllocZeroed((nuint)cowSize);
            SharedMemoryRegion.InitializeLayout(region, totalSize, 64, 1);
            var header = (SharedMemoryRegionHeader*)region;
            CopyOnWriteManager.Initialize(cowStorage, region + header->BackupZoneOffset, 64, 64);
            var manager = new LeaseManager(region, (CopyOnWriteManager*)cowStorage);
            var ids = new string[count];
            for (int i = 0; i < count; i++)
            {
                int lease = manager.GrantLease(Environment.ProcessId, 0, 1, false);
                ids[i] = LeaseManagerTestHook.LastGeneratedId.ToString(System.Globalization.CultureInfo.InvariantCulture);
                manager.ReleaseLease(lease);
            }
            File.WriteAllLines(outputPath, ids);
        }
        finally
        {
            if (cowStorage != null) NativeMemory.Free(cowStorage);
            NativeMemory.Free(region);
        }
    }

    private static void RunIdsCrossProcessTest(string executablePath, int processCount)
    {
        if (processCount < 1 || processCount > 64) throw new ArgumentOutOfRangeException(nameof(processCount));
        string dir = Path.Combine(AppContext.BaseDirectory, ".cpm-idtest-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            string sharedState = Path.Combine(dir, "state");
            Environment.SetEnvironmentVariable("CPM_ID_STATE_DIR", sharedState);
            var children = new List<System.Diagnostics.Process>();
            for (int i = 0; i < processCount; i++)
            {
                string result = Path.Combine(dir, i + ".txt");
                children.Add(System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                {
                    FileName = executablePath,
                    UseShellExecute = false,
                    ArgumentList = { "--id-child", result }
                }) ?? throw new InvalidOperationException("Could not start child ID process."));
            }
            foreach (var child in children) child.WaitForExit();
            var ids = children.Select((_, i) => File.ReadAllText(Path.Combine(dir, i + ".txt"))).ToArray();
            if (children.Any(p => p.ExitCode != 0) || ids.Distinct(StringComparer.Ordinal).Count() != ids.Length)
                throw new InvalidOperationException("Cross-process ID uniqueness test failed for a shared state directory.");

            var differentDirectoryIds = new string[2];
            for (int i = 0; i < differentDirectoryIds.Length; i++)
            {
                string result = Path.Combine(dir, "isolated-" + i + ".txt");
                var child = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                {
                    FileName = executablePath,
                    UseShellExecute = false,
                    Environment = { ["CPM_ID_STATE_DIR"] = Path.Combine(dir, "isolated-state-" + i) },
                    ArgumentList = { "--id-child", result }
                }) ?? throw new InvalidOperationException("Could not start isolated ID process.");
                child.WaitForExit();
                if (child.ExitCode != 0) throw new InvalidOperationException("Isolated ID process failed.");
                differentDirectoryIds[i] = File.ReadAllText(result);
            }
            if (differentDirectoryIds[0] != differentDirectoryIds[1])
                throw new InvalidOperationException("Expected per-installation namespaces to allocate the same local sequence.");
            Console.WriteLine($"Cross-process ID tests passed: {ids.Length} unique in shared state; isolated namespaces intentionally overlap at {differentDirectoryIds[0]}.");
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    private static unsafe void RunLeasePrototype()
    {
        const int dataLength = 4096;
        const int leaseCount = 8;
        int totalSize = SharedMemoryRegion.CalculateRequiredSize(dataLength, leaseCount);
        int cowSize = CopyOnWriteManager.GetRequiredSize(dataLength);
        byte* region = (byte*)NativeMemory.AllocZeroed((nuint)totalSize);
        byte* cowStorage = (byte*)NativeMemory.AllocZeroed((nuint)(cowSize + dataLength));
        try
        {
            SharedMemoryRegion.InitializeLayout(region, totalSize, dataLength, leaseCount);
            var header = (SharedMemoryRegionHeader*)region;
            byte* backupBase = region + header->BackupZoneOffset;
            CopyOnWriteManager.Initialize(cowStorage, backupBase, dataLength, 64);
            var cow = (CopyOnWriteManager*)cowStorage;
            var manager = new LeaseManager(region, cow);
            using var client = new AgentWindowLibrary();
            client.Connect(region, Environment.ProcessId);

            int lease = manager.GrantLease(Environment.ProcessId, 128, 16, enableCow: true);
            client.AllocateSpace(lease);
            client.Write(lease, 0, new byte[] { 10, 20, 30, 40 });
            Span<byte> result = stackalloc byte[4];
            client.Read(lease, 0, result);
            if (!result.SequenceEqual(new byte[] { 10, 20, 30, 40 }))
                throw new InvalidOperationException("Lease round-trip verification failed.");
            manager.ReleaseLease(lease);

            int readLease = manager.GrantLease(Environment.ProcessId, 128, 16, enableCow: false, leaseType: LeaseType.Read);
            bool denied = false;
            try { client.Write(readLease, 0, new byte[] { 1 }); }
            catch (UnauthorizedAccessException) { denied = true; }
            if (!denied) throw new InvalidOperationException("Read-only lease accepted a write.");
            manager.ReleaseLease(readLease);
            Console.WriteLine("Lease prototype passed: write/read round-trip, read-only enforcement, and controller release.");
        }
        finally
        {
            NativeMemory.Free(cowStorage);
            NativeMemory.Free(region);
        }
    }

    private static unsafe void RunContainerCrashDemo(int crashAfter)
    {
        if (crashAfter <= 0) throw new ArgumentOutOfRangeException(nameof(crashAfter));
        nuint size = (nuint)InstructionContainer<int>.GetRequiredSize(crashAfter + 1);
        void* memory = NativeMemory.AllocZeroed(size);
        InstructionContainer<int>.Initialize(memory, crashAfter + 1);
        ref var container = ref InstructionContainer<int>.FromPointer(memory);
        for (int value = 1; value <= crashAfter; value++)
        {
            if (!container.TryAdd(ref value)) throw new InvalidOperationException("Container append unexpectedly failed.");
        }
        Console.WriteLine($"Simulating abrupt process termination after {crashAfter} appends.");
        Environment.FailFast("Intentional CPM container crash demonstration.");
    }

    private static void RunContainerPrototype()
    {
        // 计算容纳 1000 个 int 元素所需的容器总内存大小
        var size = InstructionContainer<int>.GetRequiredSize(1000);
        Console.WriteLine(size);

        unsafe
        {
            // 分配并清零容器所需内存
            var ptr = NativeMemory.AllocZeroed((UIntPtr)size);
            try
            {
                // 初始化容器，容量为 1000
                InstructionContainer<int>.Initialize(ptr, 1000);

                // 从指针处获取容器实例
                ref var c = ref InstructionContainer<int>.FromPointer(ptr);

                // 连续向容器中追加 100 个递增的整数值
                var value = 0;
                for (var i = 0; i < 100; i++)
                {
                    value++;
                    c.TryAdd(ref value);
                }

                // 冻结容器，遍历快照。容器随本次分配一并销毁，因此此演示
                // 不调用 token.Dispose（其语义是清空并重新开放容器）。
                var token = c.Freeze();
                foreach (var e in token.AsSpan())
                {
                    Console.WriteLine(e);
                }
                Console.WriteLine(token[12]);
            }
            finally
            {
                // 释放分配的原生内存
                NativeMemory.Free(ptr);
            }
        }
	}
}