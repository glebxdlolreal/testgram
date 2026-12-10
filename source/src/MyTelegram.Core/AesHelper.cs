using System.Buffers;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Security.Cryptography;
using AesNi = System.Runtime.Intrinsics.X86.Aes;
using Sse2 = System.Runtime.Intrinsics.X86.Sse2;

namespace MyTelegram.Core;

public class AesHelper : IAesHelper, ISingletonDependency
{
    private const int TagSize = 16;

    public void EncryptGcm(ReadOnlySpan<byte> plainText, Span<byte> cipherText,
        ReadOnlySpan<byte> key,
        Span<byte> nonce, Span<byte> tag, ReadOnlySpan<byte> associatedData = default)
    {
        RandomNumberGenerator.Fill(nonce);
        using var aes = new AesGcm(key, TagSize);
        aes.Encrypt(nonce, plainText, cipherText, tag, associatedData);
    }

    public void DecryptGcm(Span<byte> plainText, ReadOnlySpan<byte> cipherText,
        ReadOnlySpan<byte> key,
        ReadOnlySpan<byte> nonce, ReadOnlySpan<byte> tag, ReadOnlySpan<byte> associatedData = default)
    {
        using var aes = new AesGcm(key, TagSize);
        aes.Decrypt(nonce, cipherText, tag, plainText, associatedData);
    }

    public void EncryptIge(ReadOnlySpan<byte> source, byte[] key, ReadOnlySpan<byte> iv, Span<byte> destination)
    {
        AesIgeCore(source, key, iv, destination, encrypt: true);
    }

    public void DecryptIge(ReadOnlySpan<byte> source, byte[] key, ReadOnlySpan<byte> iv, Span<byte> destination)
    {
        AesIgeCore(source, key, iv, destination, encrypt: false);
    }

    public void Ctr256Encrypt(Memory<byte> source, byte[] key, byte[] iv, long offset)
    {
        Ctr256Encrypt(source, source, key, iv, offset);
    }

    private static void AesIgeCore(ReadOnlySpan<byte> source, byte[] key, ReadOnlySpan<byte> iv, Span<byte> destination,
        bool encrypt)
    {
        if (source.Length % 16 != 0)
        {
            throw new ArgumentException("Aes ige input size not divisible by 16");
        }

        if (destination.Length < source.Length)
        {
            throw new ArgumentException("Destination buffer is too small.", nameof(destination));
        }

        if (iv.Length < 32)
        {
            throw new ArgumentException("IV must be at least 32 bytes.", nameof(iv));
        }

        if (source.IsEmpty)
        {
            return;
        }

        if (AesNi.IsSupported && Sse2.IsSupported && key.Length == 32)
        {
            Aes256IgeHardware(source, key, iv, destination, encrypt);
            return;
        }

        var outputBytes = ArrayPool<byte>.Shared.Rent(source.Length);
        try
        {
            AesIgeManagedFallback(source, key, iv, outputBytes, encrypt);
            outputBytes.AsSpan(0, source.Length).CopyTo(destination);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(outputBytes, clearArray: true);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<byte> Expand256KeyA(Vector128<byte> t1, Vector128<byte> t2)
    {
        t2 = Sse2.Shuffle(t2.AsInt32(), 0xFF).AsByte();
        var t4 = Sse2.ShiftLeftLogical128BitLane(t1, 4);
        t1 = Sse2.Xor(t1, t4);
        t4 = Sse2.ShiftLeftLogical128BitLane(t4, 4);
        t1 = Sse2.Xor(t1, t4);
        t4 = Sse2.ShiftLeftLogical128BitLane(t4, 4);
        t1 = Sse2.Xor(t1, t4);
        return Sse2.Xor(t1, t2);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<byte> Expand256KeyB(Vector128<byte> t1, Vector128<byte> t3)
    {
        var t4 = AesNi.KeygenAssist(t1, 0x00);
        var t2 = Sse2.Shuffle(t4.AsInt32(), 0xAA).AsByte();
        t4 = Sse2.ShiftLeftLogical128BitLane(t3, 4);
        t3 = Sse2.Xor(t3, t4);
        t4 = Sse2.ShiftLeftLogical128BitLane(t4, 4);
        t3 = Sse2.Xor(t3, t4);
        t4 = Sse2.ShiftLeftLogical128BitLane(t4, 4);
        t3 = Sse2.Xor(t3, t4);
        return Sse2.Xor(t3, t2);
    }

    private static void Aes256IgeHardware(ReadOnlySpan<byte> source, byte[] key, ReadOnlySpan<byte> iv,
        Span<byte> destination, bool encrypt)
    {
        ref var keyRef = ref MemoryMarshal.GetArrayDataReference(key);
        var rk0 = Unsafe.ReadUnaligned<Vector128<byte>>(ref keyRef);
        var rk1 = Unsafe.ReadUnaligned<Vector128<byte>>(ref Unsafe.Add(ref keyRef, 16));
        var rk2 = Expand256KeyA(rk0, AesNi.KeygenAssist(rk1, 0x01));
        var rk3 = Expand256KeyB(rk2, rk1);
        var rk4 = Expand256KeyA(rk2, AesNi.KeygenAssist(rk3, 0x02));
        var rk5 = Expand256KeyB(rk4, rk3);
        var rk6 = Expand256KeyA(rk4, AesNi.KeygenAssist(rk5, 0x04));
        var rk7 = Expand256KeyB(rk6, rk5);
        var rk8 = Expand256KeyA(rk6, AesNi.KeygenAssist(rk7, 0x08));
        var rk9 = Expand256KeyB(rk8, rk7);
        var rk10 = Expand256KeyA(rk8, AesNi.KeygenAssist(rk9, 0x10));
        var rk11 = Expand256KeyB(rk10, rk9);
        var rk12 = Expand256KeyA(rk10, AesNi.KeygenAssist(rk11, 0x20));
        var rk13 = Expand256KeyB(rk12, rk11);
        var rk14 = Expand256KeyA(rk12, AesNi.KeygenAssist(rk13, 0x40));

        ref var ivRef = ref MemoryMarshal.GetReference(iv);
        var iv0 = Unsafe.ReadUnaligned<Vector128<byte>>(ref ivRef);
        var iv1 = Unsafe.ReadUnaligned<Vector128<byte>>(ref Unsafe.Add(ref ivRef, 16));

        ref var srcRef = ref MemoryMarshal.GetReference(source);
        ref var dstRef = ref MemoryMarshal.GetReference(destination);
        var length = source.Length;

        if (encrypt)
        {
            var prev0 = iv0;
            var prev1 = iv1;
            for (var offset = 0; offset < length; offset += 16)
            {
                var input = Unsafe.ReadUnaligned<Vector128<byte>>(ref Unsafe.Add(ref srcRef, offset));
                var state = Sse2.Xor(Sse2.Xor(input, prev0), rk0);
                state = AesNi.Encrypt(state, rk1);
                state = AesNi.Encrypt(state, rk2);
                state = AesNi.Encrypt(state, rk3);
                state = AesNi.Encrypt(state, rk4);
                state = AesNi.Encrypt(state, rk5);
                state = AesNi.Encrypt(state, rk6);
                state = AesNi.Encrypt(state, rk7);
                state = AesNi.Encrypt(state, rk8);
                state = AesNi.Encrypt(state, rk9);
                state = AesNi.Encrypt(state, rk10);
                state = AesNi.Encrypt(state, rk11);
                state = AesNi.Encrypt(state, rk12);
                state = AesNi.Encrypt(state, rk13);
                state = AesNi.EncryptLast(state, rk14);
                var output = Sse2.Xor(state, prev1);
                Unsafe.WriteUnaligned(ref Unsafe.Add(ref dstRef, offset), output);
                prev0 = output;
                prev1 = input;
            }
        }
        else
        {
            var dk0 = rk14;
            var dk1 = AesNi.InverseMixColumns(rk13);
            var dk2 = AesNi.InverseMixColumns(rk12);
            var dk3 = AesNi.InverseMixColumns(rk11);
            var dk4 = AesNi.InverseMixColumns(rk10);
            var dk5 = AesNi.InverseMixColumns(rk9);
            var dk6 = AesNi.InverseMixColumns(rk8);
            var dk7 = AesNi.InverseMixColumns(rk7);
            var dk8 = AesNi.InverseMixColumns(rk6);
            var dk9 = AesNi.InverseMixColumns(rk5);
            var dk10 = AesNi.InverseMixColumns(rk4);
            var dk11 = AesNi.InverseMixColumns(rk3);
            var dk12 = AesNi.InverseMixColumns(rk2);
            var dk13 = AesNi.InverseMixColumns(rk1);
            var dk14 = rk0;

            var prev0 = iv1;
            var prev1 = iv0;
            for (var offset = 0; offset < length; offset += 16)
            {
                var input = Unsafe.ReadUnaligned<Vector128<byte>>(ref Unsafe.Add(ref srcRef, offset));
                var state = Sse2.Xor(Sse2.Xor(input, prev0), dk0);
                state = AesNi.Decrypt(state, dk1);
                state = AesNi.Decrypt(state, dk2);
                state = AesNi.Decrypt(state, dk3);
                state = AesNi.Decrypt(state, dk4);
                state = AesNi.Decrypt(state, dk5);
                state = AesNi.Decrypt(state, dk6);
                state = AesNi.Decrypt(state, dk7);
                state = AesNi.Decrypt(state, dk8);
                state = AesNi.Decrypt(state, dk9);
                state = AesNi.Decrypt(state, dk10);
                state = AesNi.Decrypt(state, dk11);
                state = AesNi.Decrypt(state, dk12);
                state = AesNi.Decrypt(state, dk13);
                state = AesNi.DecryptLast(state, dk14);
                var output = Sse2.Xor(state, prev1);
                Unsafe.WriteUnaligned(ref Unsafe.Add(ref dstRef, offset), output);
                prev0 = output;
                prev1 = input;
            }
        }
    }

    internal static void AesIgeManagedFallback(ReadOnlySpan<byte> source, byte[] key, ReadOnlySpan<byte> iv,
        byte[] destination, bool encrypt)
    {
        using var aes = Aes.Create();
        aes.Mode = CipherMode.ECB;
        aes.Padding = PaddingMode.Zeros;

        using var cryptor = encrypt ? aes.CreateEncryptor(key, null) : aes.CreateDecryptor(key, null);
        Span<byte> ivBytes = stackalloc byte[32];
        iv[..32].CopyTo(ivBytes);

        var prevBytes = ivBytes;
        var inputSpan = MemoryMarshal.Cast<byte, long>(source);
        var outputSpan = MemoryMarshal.Cast<byte, long>(destination.AsSpan(0, source.Length));
        var prev = MemoryMarshal.Cast<byte, long>(prevBytes);
        if (!encrypt)
        {
            (prev[2], prev[0]) = (prev[0], prev[2]);
            (prev[3], prev[1]) = (prev[1], prev[3]);
        }

        for (int i = 0, count = source.Length / 8; i < count;)
        {
            outputSpan[i] = inputSpan[i] ^ prev[0];
            outputSpan[i + 1] = inputSpan[i + 1] ^ prev[1];
            cryptor.TransformBlock(destination,
                i * 8,
                16,
                destination,
                i * 8);
            prev[0] = outputSpan[i] ^= prev[2];
            prev[1] = outputSpan[i + 1] ^= prev[3];
            prev[2] = inputSpan[i++];
            prev[3] = inputSpan[i++];
        }
    }

    public void Ctr256Encrypt(Memory<byte> source, Memory<byte> encryptedData, byte[] key, byte[] iv, long offset)
    {
        const int blockSize = 16;

        if (key is not { Length: 32 }) // 256 bits = 32 bytes
        {
            throw new ArgumentException("Key must be 256 bits (32 bytes).", nameof(key));
        }

        if (iv is not { Length: blockSize }) // 16 bytes for AES block size
        {
            throw new ArgumentException($"IV must be {blockSize} bytes.", nameof(iv));
        }

        using var aes = Aes.Create();
        aes.Key = key;
        aes.Mode = CipherMode.ECB;
        aes.Padding = PaddingMode.None;

        using var encryptor = aes.CreateEncryptor();

        var blockOffset = (int)(offset % blockSize);
        var blockIndex = offset / blockSize;
        var totalLength = blockOffset + source.Length;
        var blocks = (totalLength + blockSize - 1) / blockSize;

        var encryptedDataSpan = encryptedData.Span;

        var counterBlock = ArrayPool<byte>.Shared.Rent(blockSize);
        var outputBuffer = ArrayPool<byte>.Shared.Rent(blockSize);

        try
        {
            var dataIndex = 0;
            // 12 bytes of IV + 4 bytes of counter
            var ivSpan = iv.AsSpan()[..12];
            for (var i = 0; i < blocks; i++)
            {
                var counter = (uint)(blockIndex + i);

                ivSpan.CopyTo(counterBlock);
                counterBlock[12] = (byte)(counter >> 24);
                counterBlock[13] = (byte)(counter >> 16);
                counterBlock[14] = (byte)(counter >> 8);
                counterBlock[15] = (byte)counter;

                encryptor.TransformBlock(counterBlock, 0, blockSize, outputBuffer, 0);

                var outputBufferStart = i == 0 ? blockOffset : 0;
                var chunkSize = Math.Min(blockSize - outputBufferStart, encryptedDataSpan.Length - dataIndex);

                for (var j = 0; j < chunkSize; j++)
                {
                    encryptedDataSpan[dataIndex] ^= outputBuffer[outputBufferStart + j];
                    dataIndex++;
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(counterBlock);
            ArrayPool<byte>.Shared.Return(outputBuffer);
        }
    }

    public void CtrEncrypt(ReadOnlySpan<byte> input, Span<byte> destination, byte[] key, byte[] iv,
        ulong offset = 0)
    {
        if (input.Length != destination.Length)
        {
            throw new ArgumentException("Input and output must be the same length.");
        }

        using var aes = Aes.Create();
        aes.Mode = CipherMode.ECB;
        aes.Padding = PaddingMode.None;
        aes.Key = key;
        using var encryptor = aes.CreateEncryptor();

        const int blockSize = 16;
        const int blocksPerBatch = 32;
        const int batchSize = blockSize * blocksPerBatch;

        Span<byte> counter = stackalloc byte[blockSize];
        iv.CopyTo(counter);
        AddToCounter(counter, offset / blockSize);

        var counterBatch = ArrayPool<byte>.Shared.Rent(batchSize);
        var encryptedBytes = ArrayPool<byte>.Shared.Rent(batchSize);
        var encryptedSpan = encryptedBytes.AsSpan();
        var counterBatchSpan = counterBatch.AsSpan();

        var inputOffset = 0;
        var blockOffset = (int)(offset % blockSize);
        var length = input.Length;

        Span<byte> tempCounter = stackalloc byte[blockSize];
        counter.CopyTo(tempCounter);
        try
        {
            while (inputOffset < length)
            {
                var remaining = length - inputOffset;
                var blocksToGen = Math.Min(blocksPerBatch, (remaining + blockOffset + blockSize - 1) / blockSize);
                var bytesToXor = Math.Min(remaining, blocksToGen * blockSize - blockOffset);

                for (var i = 0; i < blocksToGen; i++)
                {
                    tempCounter.CopyTo(counterBatchSpan.Slice(i * blockSize, blockSize));
                    IncrementCounter(tempCounter);
                }

                encryptor.TransformBlock(counterBatch, 0, blocksToGen * blockSize, encryptedBytes, 0);

                var keyStreamSpan = encryptedSpan.Slice(blockOffset, bytesToXor);
                var inputSpan = input.Slice(inputOffset, bytesToXor);
                var outputSpan = destination.Slice(inputOffset, bytesToXor);

                if (Vector.IsHardwareAccelerated && bytesToXor >= Vector<byte>.Count)
                {
                    var simdCount = bytesToXor - bytesToXor % Vector<byte>.Count;
                    for (var i = 0; i < simdCount; i += Vector<byte>.Count)
                    {
                        var vInput = new Vector<byte>(inputSpan[i..]);
                        var vKey = new Vector<byte>(keyStreamSpan[i..]);
                        (vInput ^ vKey).CopyTo(outputSpan[i..]);
                    }

                    for (var i = simdCount; i < bytesToXor; i++)
                    {
                        outputSpan[i] = (byte)(inputSpan[i] ^ keyStreamSpan[i]);
                    }
                }
                else
                {
                    for (var i = 0; i < bytesToXor; i++)
                    {
                        outputSpan[i] = (byte)(inputSpan[i] ^ keyStreamSpan[i]);
                    }
                }

                inputOffset += bytesToXor;
                blockOffset = 0;
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(counterBatch);
            ArrayPool<byte>.Shared.Return(encryptedBytes);
        }
    }

    public void CtrEncrypt(ReadOnlyMemory<byte> input, Memory<byte> destination, byte[] key, byte[] iv, ulong offset = 0)
    {
        CtrEncrypt(input.Span, destination.Span, key, iv, offset);
    }

    private static void IncrementCounter(Span<byte> counter)
    {
        for (var i = counter.Length - 1; i >= 0; i--)
        {
            if (++counter[i] != 0)
            {
                break;
            }
        }
    }

    private static void AddToCounter(Span<byte> counter, ulong value)
    {
        for (var i = 0; i < 8; i++)
        {
            var index = counter.Length - 1 - i;
            value += counter[index];
            counter[index] = (byte)value;
            value >>= 8;
        }
    }
}