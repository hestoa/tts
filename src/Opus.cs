using System.Runtime.InteropServices;

namespace Tts;

internal sealed unsafe class OpusEncoder : IDisposable
{
    private const int OPUS_APPLICATION_AUDIO      = 2049;
    private const int OPUS_SET_BITRATE_REQUEST    = 4002;
    private const int OPUS_SET_COMPLEXITY_REQUEST = 4010;
    private const int OPUS_SET_SIGNAL_REQUEST     = 4024;
    private const int OPUS_SIGNAL_MUSIC           = 3002;

    [DllImport("engine2")]
    private static extern nint opus_encoder_create(int fs, int channels, int application, out int error);

    [DllImport("engine2")]
    private static extern void opus_encoder_destroy(nint st);

    [DllImport("engine2")]
    private static extern int opus_encode_float(nint st, float* pcm, int frameSize, byte* data, int maxDataBytes);

    [DllImport("engine2")]
    private static extern int opus_encoder_ctl(nint st, int request, int value);

    private nint _handle;

    public static void InstallResolver(string gameBinDir)
    {
        try
        {
            NativeLibrary.SetDllImportResolver(typeof(OpusEncoder).Assembly, (name, _, _) =>
            {
                if (name != "engine2")
                {
                    return 0;
                }

                var file = OperatingSystem.IsWindows() ? "engine2.dll" : "libengine2.so";
                var dir  = OperatingSystem.IsWindows() ? "win64" : "linuxsteamrt64";

                if (NativeLibrary.TryLoad(file, out var h) || NativeLibrary.TryLoad(Path.Combine(gameBinDir, dir, file), out h))
                {
                    return h;
                }

                return 0;
            });
        }
        catch (InvalidOperationException)
        {
        }
    }

    public OpusEncoder(int sampleRate, int channels, int bitrate, int complexity)
    {
        _handle = opus_encoder_create(sampleRate, channels, OPUS_APPLICATION_AUDIO, out var error);

        if (error != 0 || _handle == 0)
        {
            throw new InvalidOperationException($"opus_encoder_create failed: {error}");
        }

        opus_encoder_ctl(_handle, OPUS_SET_BITRATE_REQUEST, bitrate);
        opus_encoder_ctl(_handle, OPUS_SET_COMPLEXITY_REQUEST, Math.Clamp(complexity, 0, 10));
        opus_encoder_ctl(_handle, OPUS_SET_SIGNAL_REQUEST, OPUS_SIGNAL_MUSIC);
    }

    public int Encode(ReadOnlySpan<float> pcm, int frameSize, Span<byte> output)
    {
        ObjectDisposedException.ThrowIf(_handle == 0, this);

        fixed (float* pIn = pcm)
        fixed (byte* pOut = output)
        {
            var n = opus_encode_float(_handle, pIn, frameSize, pOut, output.Length);

            if (n < 0)
            {
                throw new InvalidOperationException($"opus_encode_float failed: {n}");
            }

            return n;
        }
    }

    public void Dispose()
    {
        if (_handle != 0)
        {
            opus_encoder_destroy(_handle);
            _handle = 0;
        }
    }
}
