using Hypera.Audio;
using NLayer;
using NVorbis;

namespace Hypera.Libretro.Audio;

/// <summary>
/// Pure managed MP3 audio stream decoder backed by NLayer (<see cref="MpegFile"/>).
/// </summary>
public sealed class Mp3StreamDecoder : IAudioStreamDecoder
{
    public bool CanDecode(AudioContainerFormat format, ReadOnlySpan<byte> data)
    {
        if (format == AudioContainerFormat.Mp3)
        {
            return true;
        }

        if (data.Length >= 3 && data[0] == (byte)'I' && data[1] == (byte)'D' && data[2] == (byte)'3')
        {
            return true;
        }

        return data.Length >= 2 && data[0] == 0xFF && (data[1] & 0xE0) == 0xE0;
    }

    public DecodedAudioClip Decode(ReadOnlySpan<byte> data, int targetSampleRate)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(targetSampleRate);
        if (data.IsEmpty)
        {
            throw new InvalidDataException("MP3 audio payload is empty.");
        }

        using var stream = new MemoryStream(data.ToArray(), writable: false);
        using var mpeg = new MpegFile(stream);

        return AudioStreamDecodeHelper.DecodeAndResample(
            mpeg.SampleRate,
            mpeg.Channels,
            targetSampleRate,
            AudioContainerFormat.Mp3,
            mpeg.ReadSamples);
    }
}

/// <summary>
/// Pure managed Ogg Vorbis audio stream decoder backed by NVorbis (<see cref="VorbisReader"/>).
/// </summary>
public sealed class OggVorbisStreamDecoder : IAudioStreamDecoder
{
    public bool CanDecode(AudioContainerFormat format, ReadOnlySpan<byte> data)
    {
        if (format == AudioContainerFormat.Ogg)
        {
            return true;
        }

        return data.Length >= 4 &&
               data[0] == (byte)'O' && data[1] == (byte)'g' && data[2] == (byte)'g' && data[3] == (byte)'S';
    }

    public DecodedAudioClip Decode(ReadOnlySpan<byte> data, int targetSampleRate)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(targetSampleRate);
        if (data.IsEmpty)
        {
            throw new InvalidDataException("OGG Vorbis audio payload is empty.");
        }

        using var stream = new MemoryStream(data.ToArray(), writable: false);
        using var vorbis = new VorbisReader(stream);

        return AudioStreamDecodeHelper.DecodeAndResample(
            vorbis.SampleRate,
            vorbis.Channels,
            targetSampleRate,
            AudioContainerFormat.Ogg,
            vorbis.ReadSamples);
    }
}

public static class AudioDecoderFactory
{
    public static IReadOnlyList<IAudioStreamDecoder> CreateExtraDecoders() =>
        [new Mp3StreamDecoder(), new OggVorbisStreamDecoder()];
}

internal static class AudioStreamDecodeHelper
{
    // Cap decoded length at 20 minutes @ 48 kHz (~57.6M frames) to protect against malformed/corrupted headers.
    private const int MaxDecodedFrames = 48_000 * 60 * 20;

    internal delegate int ReadSamplesCallback(float[] buffer, int offset, int count);

    public static DecodedAudioClip DecodeAndResample(
        int sourceSampleRate,
        int channels,
        int targetSampleRate,
        AudioContainerFormat format,
        ReadSamplesCallback readSamples)
    {
        if (sourceSampleRate <= 0 || channels <= 0)
        {
            throw new InvalidDataException(
                $"Invalid {format} stream metadata: sampleRate={sourceSampleRate}, channels={channels}.");
        }

        int chunkFrames = Math.Clamp(sourceSampleRate / 5, 1024, 16384);
        float[] chunk = new float[chunkFrames * channels];
        var stereoSamples = new List<float>(Math.Min(MaxDecodedFrames, sourceSampleRate * 2) * 2);

        int totalFrames = 0;
        int samplesRead;
        while (totalFrames < MaxDecodedFrames && (samplesRead = readSamples(chunk, 0, chunk.Length)) > 0)
        {
            int framesRead = samplesRead / channels;
            if (framesRead <= 0)
            {
                break;
            }

            int framesToTake = Math.Min(framesRead, MaxDecodedFrames - totalFrames);
            if (channels == 1)
            {
                for (int f = 0; f < framesToTake; f++)
                {
                    float sample = Math.Clamp(chunk[f], -1f, 1f);
                    stereoSamples.Add(sample);
                    stereoSamples.Add(sample);
                }
            }
            else
            {
                for (int f = 0; f < framesToTake; f++)
                {
                    int baseIdx = f * channels;
                    stereoSamples.Add(Math.Clamp(chunk[baseIdx], -1f, 1f));
                    stereoSamples.Add(Math.Clamp(chunk[baseIdx + 1], -1f, 1f));
                }
            }

            totalFrames += framesToTake;
            if (framesToTake < framesRead)
            {
                break;
            }
        }

        float[] stereoSource = [.. stereoSamples];
        float[] finalSamples = sourceSampleRate == targetSampleRate
            ? stereoSource
            : ResampleLinearStereo(stereoSource, sourceSampleRate, targetSampleRate);

        return new DecodedAudioClip(targetSampleRate, finalSamples, format);
    }

    private static float[] ResampleLinearStereo(float[] source, int sourceRate, int targetRate)
    {
        int sourceFrames = source.Length / 2;
        if (sourceFrames == 0)
        {
            return [];
        }

        long rawTargetFrames = Math.Max(1L, (long)Math.Round(sourceFrames * ((double)targetRate / sourceRate)));
        int targetFrames = (int)Math.Min(rawTargetFrames, MaxDecodedFrames);
        float[] output = new float[targetFrames * 2];
        double ratio = (double)sourceRate / targetRate;

        for (int i = 0; i < targetFrames; i++)
        {
            double srcPos = i * ratio;
            int idx0 = Math.Min((int)srcPos, sourceFrames - 1);
            int idx1 = Math.Min(idx0 + 1, sourceFrames - 1);
            float frac = (float)(srcPos - idx0);

            output[i * 2] = source[idx0 * 2] + ((source[idx1 * 2] - source[idx0 * 2]) * frac);
            output[(i * 2) + 1] = source[(idx0 * 2) + 1] + ((source[(idx1 * 2) + 1] - source[(idx0 * 2) + 1]) * frac);
        }

        return output;
    }
}
