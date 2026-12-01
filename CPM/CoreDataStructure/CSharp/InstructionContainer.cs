using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace CPM.CoreDataStructure.CSharp
{
    [StructLayout(LayoutKind.Sequential, Size = 16)]
    public unsafe struct InstructionContainer<T>
        where T : unmanaged
    {
        const int OffsetFixedCapacity = 0;
        const int OffsetCount         = 4;
        const int OffsetActiveWriters = 8;
        const int OffsetState         = 12;

        private static ref int AsRefInt(void* ptr)
            => ref Unsafe.AsRef<int>(ptr);

        public static int GetRequiredSize(int capacity)
        {
            if (capacity < 0) throw new ArgumentOutOfRangeException(nameof(capacity));
            return checked(16 + checked(capacity * sizeof(T)));
        }

        public static ref InstructionContainer<T> FromPointer(void* ptr)
            => ref Unsafe.AsRef<InstructionContainer<T>>(ptr);

        public static void Initialize(void* ptr, int fixedCapacity)
        {
            if (ptr == null) throw new ArgumentNullException(nameof(ptr));
            _ = GetRequiredSize(fixedCapacity);
            var b = (byte*)ptr;
            AsRefInt(b + OffsetFixedCapacity) = fixedCapacity;
            AsRefInt(b + OffsetCount )         = 0;
            AsRefInt(b + OffsetActiveWriters) = 0;
            AsRefInt(b + OffsetState)         = (int)ContainerState.Open;
        }

        public readonly int Count
        {
            get
            {
                var p = (byte*)Unsafe.AsPointer(ref Unsafe.AsRef(in this));
                return Volatile.Read(ref AsRefInt(p + OffsetCount ));
            }
        }

        public readonly int Capacity
        {
            get
            {
                var p = (byte*)Unsafe.AsPointer(ref Unsafe.AsRef(in this));
                return AsRefInt(p + OffsetFixedCapacity);
            }
        }

        public bool TryAdd(ref T value)
        {
            var b = (byte*)Unsafe.AsPointer(ref this);

            ref var state = ref AsRefInt(b + OffsetState);
            if (Volatile.Read(ref state) != (int)ContainerState.Open)
                return false;

            ref var writers = ref AsRefInt(b + OffsetActiveWriters);
            Interlocked.Increment(ref writers);

            if (Volatile.Read(ref state) != (int)ContainerState.Open)
            {
                Interlocked.Decrement(ref writers);
                return false;
            }

            // Reserve a slot only while count is below capacity. Increment-then-rollback
            // lets count transiently exceed capacity and makes reservation harder to reason about.
            ref var count = ref AsRefInt(b + OffsetCount);
            var cap = AsRefInt(b + OffsetFixedCapacity);
            int index;
            while (true)
            {
                var current = Volatile.Read(ref count);
                if (current >= cap)
                {
                    Interlocked.Decrement(ref writers);
                    return false;
                }

                index = Interlocked.CompareExchange(ref count, current + 1, current);
                if (index == current)
                    break;
            }

            ((T*)(b + 16))[index] = value;
            Interlocked.MemoryBarrier();
            Interlocked.Decrement(ref writers);
            return true;
        }

        public readonly ExclusiveToken Freeze()
        {
            var b = (byte*)Unsafe.AsPointer(ref Unsafe.AsRef(in this));

            ref var state = ref AsRefInt(b + OffsetState);
            var previous = Interlocked.CompareExchange(
                ref state,
                (int)ContainerState.Frozen,
                (int)ContainerState.Open);

            if (previous != (int)ContainerState.Open)
                throw new InvalidOperationException(
                    $"Container state is {(ContainerState)previous}");

            ref var writers = ref AsRefInt(b + OffsetActiveWriters);
            SpinWait spin = default;
            while (Volatile.Read(ref writers) != 0)
                spin.SpinOnce();

            Interlocked.MemoryBarrier();

            return new ExclusiveToken(
                (InstructionContainer<T>*)b,
                (T*)(b + 16));
        }

        internal void ClearInternal()
        {
            var b = (byte*)Unsafe.AsPointer(ref this);
            AsRefInt(b + OffsetCount ) = 0;
        }

        internal void ReopenInternal()
        {
            var b = (byte*)Unsafe.AsPointer(ref this);
            AsRefInt(b + OffsetCount ) = 0;
            Interlocked.Exchange(ref AsRefInt(b + OffsetState), (int)ContainerState.Open);
        }

        public readonly void DisposeContainer()
        {
            var b = (byte*)Unsafe.AsPointer(ref Unsafe.AsRef(in this));
            ref var state = ref AsRefInt(b + OffsetState);
            Interlocked.Exchange(ref state, (int)ContainerState.Disposed);

            // Closing admission before waiting ensures no writer can still access the
            // backing storage when disposal returns. This also waits for a Freeze that
            // transitioned state before it finished draining its writers.
            ref var writers = ref AsRefInt(b + OffsetActiveWriters);
            SpinWait spin = default;
            while (Volatile.Read(ref writers) != 0)
                spin.SpinOnce();
            Interlocked.MemoryBarrier();
        }

        // ========== ExclusiveToken：统一使用偏移访问头部 ==========
        public struct ExclusiveToken : IDisposable
        {
            readonly InstructionContainer<T>* _container;
            public readonly T* Instructions;

            public readonly ref T this[int index]
            {
                get
                {
                    if ((uint)index >= (uint)Count)
                        throw new IndexOutOfRangeException();

                    return ref Instructions[index];
                }
            }

            internal ExclusiveToken(InstructionContainer<T>* container, T* instructions)
            {
                _container = container;
                Instructions = instructions;
            }

            // 所有对头部的访问都通过指针 + 偏移
            public readonly int Count
            {
                get
                {
                    var b = (byte*)_container;
                    return Volatile.Read(ref AsRefInt(b + OffsetCount ));
                }
            }

            public readonly int Capacity
            {
                get
                {
                    var b = (byte*)_container;
                    return AsRefInt(b + OffsetFixedCapacity);
                }
            }

            public readonly Span<T> AsSpan()
                => new Span<T>(Instructions, Count);

            public readonly void Clear()
            {
                var b = (byte*)_container;
                AsRefInt(b + OffsetCount ) = 0;
            }

            public readonly void ClearAndReopen()
            {
                var b = (byte*)_container;
                ref var state = ref AsRefInt(b + OffsetState);
                if (Volatile.Read(ref state) != (int)ContainerState.Frozen)
                    throw new InvalidOperationException($"Container state is {(ContainerState)Volatile.Read(ref state)}");
                if (Interlocked.CompareExchange(ref state, (int)ContainerState.Open, (int)ContainerState.Frozen) != (int)ContainerState.Frozen)
                    throw new InvalidOperationException($"Container state is {(ContainerState)Volatile.Read(ref state)}");
                AsRefInt(b + OffsetCount) = 0;
            }

            public readonly ref T GetAt(int index)
            {
                if ((uint)index >= (uint)Capacity)
                    throw new IndexOutOfRangeException();

                return ref Instructions[index];
            }

            public void Dispose()
            {
                var b = (byte*)_container;
                ref var state = ref AsRefInt(b + OffsetState);
                if (Volatile.Read(ref state) != (int)ContainerState.Frozen) return;

                // Do not use Exchange here: DisposeContainer may have won the race and
                // moved the state to Disposed, which must never be changed back to Open.
                AsRefInt(b + OffsetCount) = 0;
                Interlocked.CompareExchange(ref state, (int)ContainerState.Open, (int)ContainerState.Frozen);
            }
        }
    }

    internal enum ContainerState : int
    {
        Open = 0,
        Frozen = 1,
        Disposed = 2
    }
}