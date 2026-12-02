using System.Reflection;
using System.Runtime.CompilerServices;
using Google.Protobuf;
using Sharp.Shared.Units;
using Tts.Shared;

namespace Tts;

internal static class Warmup
{
    private const BindingFlags All = BindingFlags.DeclaredOnly | BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

    public static int Run(TtsConfig cfg)
    {
        var count = 0;

        foreach (var type in typeof(Warmup).Assembly.GetTypes().Where(t => !t.ContainsGenericParameters))
        {
            foreach (var method in type.GetMethods(All).Concat<MethodBase>(type.GetConstructors(All)))
            {
                if (method.IsAbstract || method.ContainsGenericParameters)
                {
                    continue;
                }

                try
                {
                    RuntimeHelpers.PrepareMethod(method.MethodHandle);
                    count++;
                }
                catch (Exception e) when (e is TypeLoadException or IOException)
                {
                }
            }
        }

        MediaFetcher.IsYoutubeUrl("https://youtu.be/x");

        using var engine = new AudioEngine(null, cfg, () => [(default(PlayerSlot), 0UL)], (_, _) => 1f, _ => 1, () => 0);

        var cast = new Cast(CastKind.Tts, 0, "", "");
        cast.Stream.Write(new float[MediaFetcher.SampleRate], MediaFetcher.SampleRate);
        cast.Stream.Complete();

        engine.Add(cast);

        for (var i = 0; i < 10; i++)
        {
            engine.OnGameFrame();
            Thread.Sleep(10);
        }

        _ = new CSVCMsg_VoiceData { Audio = new CMsgVoiceAudio { VoiceData = ByteString.Empty }, Entity = -1 }.ToByteArray();

        return count;
    }
}
