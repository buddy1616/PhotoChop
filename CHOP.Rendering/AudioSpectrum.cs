using System.Diagnostics;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Runtime.CompilerServices;
using Chop.Core;

namespace Chop.Rendering;

/// <summary>Reusable spectrum analysis of the embedded audio, independent of timeline and layer effects.</summary>
public sealed class AudioSpectrum
{
    private const int Rate = 24_000;
    private const int Window = 2048;
    private const int Hop = Window / 2;
    private const int PeakWindow = 128;
    private static readonly ConditionalWeakTable<byte[], Lazy<AudioSpectrum>> cache = new();
    private static readonly double[] taper = Enumerable.Range(0, Window)
        .Select(i => .5 - .5 * Math.Cos(2 * Math.PI * i / (Window - 1))).ToArray();
    private static readonly Complex[][] stages = Enumerable.Range(1, BitOperations.Log2((uint)Window))
        .Select(stage => Enumerable.Range(0, 1 << (stage - 1))
            .Select(index => Complex.FromPolarCoordinates(1, -2 * Math.PI * index / (1 << stage))).ToArray()).ToArray();

    private readonly byte[][] spectra;
    private readonly byte[] peaks;
    public double Duration { get; }

    private AudioSpectrum(double duration, byte[][] spectra, byte[] peaks)
    {
        Duration = duration;
        this.spectra = spectra;
        this.peaks = peaks;
    }

    public static AudioSpectrum Read(byte[] audio) => cache.GetValue(audio,
        source => new(() => Decode(source))).Value;

    public double Value(double seconds, int band, int bandCount, int highPassHz = 0, int lowPassHz = Rate / 2)
    {
        if (seconds < 0 || seconds > Duration || spectra.Length == 0) return 0;
        double position = Math.Clamp(seconds * Rate / Hop, 0, spectra.Length - 1);
        int first = (int)position, second = Math.Min(first + 1, spectra.Length - 1);
        double logarithmicStart = highPassHz == 0 ? Math.Min(30, lowPassHz / 2d) : highPassHz;
        double Edge(int index) => index == 0 ? highPassHz : index == bandCount ? lowPassHz :
            logarithmicStart * Math.Pow(lowPassHz / logarithmicStart, index / (double)bandCount);
        int low = Math.Max(1, (int)Math.Ceiling(Edge(band) * Window / Rate));
        int high = Math.Min(Window / 2, (int)Math.Ceiling(Edge(band + 1) * Window / Rate));
        int a = 0, b = 0;
        for (int i = low; i < high; i++)
        {
            a = Math.Max(a, spectra[first][i]);
            b = Math.Max(b, spectra[second][i]);
        }
        return (a + (b - a) * (position - first)) / 255;
    }

    public double Peak(double start, double end)
    {
        int first = (int)Math.Clamp(Math.Floor(start * Rate / PeakWindow), 0, peaks.Length);
        int last = (int)Math.Clamp(Math.Ceiling(end * Rate / PeakWindow), first, peaks.Length);
        byte peak = 0;
        for (int i = first; i < last; i++) peak = Math.Max(peak, peaks[i]);
        return peak / 255d;
    }

    private static AudioSpectrum Decode(byte[] audio)
    {
        var start = new ProcessStartInfo("ffmpeg")
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true,
            RedirectStandardOutput = true, RedirectStandardError = true
        };
        string inputFormat = AudioLayer.Identify(audio) == AudioFormat.Wave ? "wav" : "mp3";
        foreach (string arg in new[] { "-hide_banner", "-loglevel", "error", "-f", inputFormat, "-i", "pipe:0",
                     "-map", "0:a:0", "-ac", "1", "-ar", "24000", "-f", "f32le", "pipe:1" })
            start.ArgumentList.Add(arg);
        using var decoder = new Process { StartInfo = start };
        try { decoder.Start(); }
        catch (System.ComponentModel.Win32Exception error)
        { throw new InvalidDataException("Audio visualization requires FFmpeg on your PATH.", error); }

        var errorOutput = decoder.StandardError.ReadToEndAsync();
        var input = Task.Run(async () =>
        {
            using var stream = decoder.StandardInput.BaseStream;
            await stream.WriteAsync(audio).ConfigureAwait(false);
        });
        try
        {
            var samples = new float[Window];
            var work = new Complex[Window];
            var result = new List<byte[]>();
            var peaks = new List<byte>();
            var stream = decoder.StandardOutput.BaseStream;
            long count = 0;
            while (true)
            {
                samples.AsSpan(Hop).CopyTo(samples);
                var append = MemoryMarshal.AsBytes(samples.AsSpan(Hop));
                int read = stream.ReadAtLeast(append, append.Length, throwOnEndOfStream: false);
                if (read == 0) break;
                append[read..].Clear();
                count += read / sizeof(float);
                result.Add(Analyze(samples, work));
                int sampleCount = read / sizeof(float);
                for (int first = 0; first < sampleCount; first += PeakWindow)
                {
                    float peak = 0;
                    foreach (float sample in samples.AsSpan(Hop + first, Math.Min(PeakWindow, sampleCount - first)))
                        if (float.IsFinite(sample)) peak = Math.Max(peak, Math.Abs(sample));
                    peaks.Add((byte)Math.Round(Math.Min(1, peak) * 255));
                }
                if (read < append.Length) break;
            }
            decoder.WaitForExit();
            string error = errorOutput.GetAwaiter().GetResult();
            if (decoder.ExitCode != 0 || count == 0)
                throw new InvalidDataException(string.IsNullOrWhiteSpace(error) ? "No playable audio was found." : error.Trim());
            input.GetAwaiter().GetResult();
            return new(count / (double)Rate, result.ToArray(), peaks.ToArray());
        }
        finally
        {
            if (!decoder.HasExited) decoder.Kill();
            try { input.GetAwaiter().GetResult(); } catch (IOException) { }
        }
    }

    private static byte[] Analyze(float[] samples, Complex[] work)
    {
        int reverse = 0;
        for (int i = 0; i < Window; i++)
        {
            work[reverse] = float.IsFinite(samples[i]) ? samples[i] * taper[i] : 0;
            int bit = Window >> 1;
            while (bit > 0 && (reverse & bit) != 0) { reverse ^= bit; bit >>= 1; }
            reverse ^= bit;
        }
        foreach (var phases in stages)
        {
            int length = phases.Length * 2;
            for (int block = 0; block < Window; block += length)
            for (int j = 0; j < phases.Length; j++)
            {
                int first = block + j, second = first + phases.Length;
                var product = phases[j] * work[second];
                work[second] = work[first] - product;
                work[first] += product;
            }
        }
        var levels = new byte[Window / 2];
        for (int i = 1; i < Window / 2; i++)
        {
            double db = 20 * Math.Log10(Math.Max(1e-10, work[i].Magnitude * 4 / Window));
            byte level = (byte)Math.Round(Math.Clamp((db + 60) / 60, 0, 1) * 255);
            levels[i] = level;
        }
        return levels;
    }
}
