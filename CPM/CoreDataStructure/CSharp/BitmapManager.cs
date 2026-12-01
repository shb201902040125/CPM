using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace CPM.CoreDataStructure.CSharp;

[StructLayout(LayoutKind.Sequential, Size = 16)]
public unsafe struct BitmapManager
{
    const int OffsetCapacityBits = 0;
    const int OffsetWordCount    = 4;

    const int HeaderSize = 16;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ref int AsRefInt(void* ptr)
        => ref Unsafe.AsRef<int>(ptr);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ref long AsRefLong(void* ptr)
        => ref Unsafe.AsRef<long>(ptr);

    public static int GetRequiredSize(int bitCount)
    {
        if (bitCount < 0 || bitCount > 0x7FFFFFF0)
            throw new ArgumentOutOfRangeException(nameof(bitCount));
        
        var words = (bitCount + 63) >> 6;
        long size = HeaderSize + (long)words * sizeof(ulong);
    
        if (size > int.MaxValue)
            throw new OverflowException("Bitmap size exceeds int.MaxValue.");
        
        return (int)size;
    }

    public static ref BitmapManager FromPointer(void* ptr)
        => ref Unsafe.AsRef<BitmapManager>(ptr);

    public static void Initialize(void* ptr, int bitCount)
    {
        var words = (bitCount + 63) >> 6;

        var b = (byte*)ptr;

        AsRefInt(b + OffsetCapacityBits) = bitCount;
        AsRefInt(b + OffsetWordCount)    = words;

        Unsafe.InitBlock(b + HeaderSize, 0, (uint)(words * sizeof(ulong)));
    }

    ulong* Words
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => (ulong*)((byte*)Unsafe.AsPointer(ref this) + HeaderSize);
    }

    public int CapacityBits
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => AsRefInt((byte*)Unsafe.AsPointer(ref this) + OffsetCapacityBits);
    }

    public int WordCount
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => AsRefInt((byte*)Unsafe.AsPointer(ref this) + OffsetWordCount);
    }


    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool Read(int bitIndex)
    {
        if ((uint)bitIndex >= (uint)CapacityBits)
        {
            throw new ArgumentOutOfRangeException(
                nameof(bitIndex), 
                $"Bit index {bitIndex} exceeds capacity {CapacityBits}.");
        }

        var word = bitIndex >> 6;
        var bit  = bitIndex & 63;

        var value = Volatile.Read(ref Words[word]);

        return ((value >> bit) & 1UL) != 0;
    }
    
    public bool Set(int bitIndex)
    {
        if ((uint)bitIndex >= (uint)CapacityBits)
        {
            throw new ArgumentOutOfRangeException(
                nameof(bitIndex), 
                $"Bit index {bitIndex} exceeds capacity {CapacityBits}.");
        }

        var word = bitIndex >> 6;
        var bit  = bitIndex & 63;

        var mask = 1UL << bit;

        ref var location = ref AsRefLong(Words + word);

        while (true)
        {
            var oldValue = (ulong)Volatile.Read(ref location);

            if ((oldValue & mask) != 0)
            {
                return false;
            }

            var newValue = oldValue | mask;

            var prev = Interlocked.CompareExchange(ref location, (long)newValue, (long)oldValue);

            if ((ulong)prev == oldValue)
            {
                return true;
            }
        }
    }

    public bool Clear(int bitIndex)
    {
        if ((uint)bitIndex >= (uint)CapacityBits)
        {
            throw new ArgumentOutOfRangeException(
                nameof(bitIndex), 
                $"Bit index {bitIndex} exceeds capacity {CapacityBits}.");
        }

        var word = bitIndex >> 6;
        var bit  = bitIndex & 63;

        var mask = 1UL << bit;

        ref var location = ref AsRefLong(Words + word);

        while (true)
        {
            var oldValue = (ulong)Volatile.Read(ref location);

            if ((oldValue & mask) == 0)
            {
                return false;
            }

            var newValue = oldValue & ~mask;

            var prev = Interlocked.CompareExchange(ref location, (long)newValue, (long)oldValue);

            if ((ulong)prev == oldValue)
            {
                return true;
            }
        }
    }

    public int FindFirstZero()
    {
        var words = Words;
        var wordCount = WordCount;
        var capacity = CapacityBits;

        for (var i = 0; i < wordCount; ++i)
        {
            var value = Volatile.Read(ref words[i]);
            if (~value == 0UL) continue;

            var bit = BitOperations.TrailingZeroCount(~value);
            var index = (i << 6) + bit;
            if (index < capacity) return index;
        }
        return -1;
    }

    public int CountOnes()
    {
        var words = Words;

        var count = 0;

        for (var i = 0; i < WordCount; ++i)
        {
            var value = Volatile.Read(ref words[i]);

            count += BitOperations.PopCount(value);
        }

        return count;
    }

    public bool TryAcquireFirstZero(out int index)
    {
        var words = Words;

        var wordCount = WordCount;
        var capacity  = CapacityBits;

        for (var w = 0; w < wordCount; ++w)
        {
            ref var location = ref AsRefLong(words + w);

            while (true)
            {
                var current = (ulong)Volatile.Read(ref location);

                if (~current == 0UL)
                {
                    break;
                }

                var bit = BitOperations.TrailingZeroCount(~current);

                var mask = 1UL << bit;

                var next = current | mask;

                var prev = Interlocked.CompareExchange(ref location, (long)next, (long)current);

                if ((ulong)prev != current)
                {
                    continue;
                }
                index = (w << 6) + bit;

                if (index < capacity)
                {
                    return true;
                }
                Clear(index);
                index = -1;
                return false;

            }
        }

        index = -1;
        return false;
    }
}