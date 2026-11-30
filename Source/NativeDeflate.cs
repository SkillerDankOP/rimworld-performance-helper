using System;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Reflection;
using HarmonyLib;
using Verse;

namespace WaylithPerf;

internal sealed class NativeDeflate : Optimization
{
    private static readonly MethodInfo Target = AccessTools.Method(typeof(CompressUtility), nameof(CompressUtility.Compress), new[] { typeof(byte[]) });
    private static readonly MethodInfo Replacement = AccessTools.Method(typeof(NativeDeflate), nameof(Prefix));
    private bool verified;

    public override string Id => "native-deflate";
    public override string Label => "Native deflate for save compression";
    public override string Description => "Saving compresses planet layer data through the managed Ionic.Zlib deflate, 120-260 ms per autosave. The .NET 10 native deflate writes the same raw deflate format; the vanilla decompressor reads it back, which is checked before this turns on.";

    protected override void Patch()
    {
        if (!verified)
        {
            Verify();
            verified = true;
        }
        PerfMod.Harmony.Patch(Target, prefix: new HarmonyMethod(Replacement));
    }

    protected override void Unpatch()
    {
        PerfMod.Harmony.Unpatch(Target, Replacement);
    }

    public static byte[] Deflate(byte[] input)
    {
        using var output = new MemoryStream();
        using (var deflate = new DeflateStream(output, CompressionLevel.Optimal, leaveOpen: true))
        {
            deflate.Write(input, 0, input.Length);
        }
        return output.ToArray();
    }

    private static bool Prefix(byte[] input, ref byte[] __result)
    {
        __result = Deflate(input);
        return false;
    }

    private static void Verify()
    {
        byte[] sample = Sample(4 << 20);
        var watch = Stopwatch.StartNew();
        byte[] managed = CompressUtility.Compress(sample);
        double managedMs = watch.Elapsed.TotalMilliseconds;
        watch.Restart();
        byte[] native = Deflate(sample);
        double nativeMs = watch.Elapsed.TotalMilliseconds;
        if (!CompressUtility.Decompress(native).AsSpan().SequenceEqual(sample) || !CompressUtility.Decompress(Deflate(Array.Empty<byte>())).AsSpan().IsEmpty)
        {
            throw new InvalidOperationException("vanilla decompressor did not read native deflate output back");
        }
        Log.Message($"{PerfMod.Tag} native deflate verified on a 4 MB sample: {managedMs:0} ms -> {nativeMs:0} ms, {managed.Length / 1024} KB -> {native.Length / 1024} KB");
    }

    private static byte[] Sample(int length)
    {
        var sample = new byte[length];
        var random = new Random(1234);
        for (int i = 0; i < length; i++)
        {
            sample[i] = (byte)(random.Next(8) == 0 ? random.Next(256) : (i / 64) % 17);
        }
        return sample;
    }
}
