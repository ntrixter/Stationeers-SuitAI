using System;
using System.IO;
using System.Text;
using Newtonsoft.Json;

namespace SuitAI;

internal sealed class VoiceProfile
{
    [JsonProperty("profile_name")]
    public string ProfileName { get; set; } = "suitai_voice";

    [JsonProperty("num_steps")]
    public int NumSteps { get; set; } = 5;

    [JsonProperty("speed")]
    public float Speed { get; set; } = 1.45f;

    [JsonProperty("pitch_semitones")]
    public float PitchSemitones { get; set; } = 0.5f;

    [JsonProperty("temperature")]
    public float Temperature { get; set; } = 0.40f;

    [JsonProperty("seed")]
    public int Seed { get; set; } = 42;

    [JsonProperty("keep_consistent_voice")]
    public bool KeepConsistentVoice { get; set; } = true;

    [JsonProperty("stationeers_cleanup")]
    public bool StationeersCleanup { get; set; } = true;

    [JsonProperty("dsp")]
    public VoiceDspSettings Dsp { get; set; } = new VoiceDspSettings();

    public static VoiceProfile LoadOrDefault(string jsonPath)
    {
        if (string.IsNullOrEmpty(jsonPath) || !File.Exists(jsonPath))
            return new VoiceProfile();

        try
        {
            var profile = JsonConvert.DeserializeObject<VoiceProfile>(File.ReadAllText(jsonPath, Encoding.UTF8));
            if (profile == null) return new VoiceProfile();
            profile.Dsp ??= new VoiceDspSettings();
            return profile;
        }
        catch
        {
            return new VoiceProfile();
        }
    }

    /// <summary>Reads a 16-bit PCM WAV file into mono float samples in [-1, 1].</summary>
    public static float[] ReadMonoPcm16Wav(string wavPath, out int sampleRate)
    {
        using var fs = File.OpenRead(wavPath);
        using var br = new BinaryReader(fs, Encoding.ASCII);

        string riff = new string(br.ReadChars(4));
        if (riff != "RIFF") throw new InvalidDataException($"Not a RIFF WAV file: {wavPath}");
        br.ReadInt32(); // file size
        string wave = new string(br.ReadChars(4));
        if (wave != "WAVE") throw new InvalidDataException($"Not a WAVE file: {wavPath}");

        int channels = 0;
        int bitsPerSample = 0;
        int formatTag = 0;
        sampleRate = 0;
        byte[] dataBytes = null;

        while (fs.Position + 8 <= fs.Length)
        {
            string chunkId = new string(br.ReadChars(4));
            int chunkSize = br.ReadInt32();
            long nextChunkPos = fs.Position + chunkSize + (chunkSize & 1);

            if (chunkId == "fmt ")
            {
                formatTag = br.ReadInt16();
                channels = br.ReadInt16();
                sampleRate = br.ReadInt32();
                br.ReadInt32(); // byteRate
                br.ReadInt16(); // blockAlign
                bitsPerSample = br.ReadInt16();
            }
            else if (chunkId == "data")
            {
                dataBytes = br.ReadBytes(chunkSize);
            }

            if (nextChunkPos > fs.Length) break;
            fs.Position = nextChunkPos;
        }

        if (formatTag != 1 || bitsPerSample != 16 || channels <= 0 || sampleRate <= 0 || dataBytes == null)
            throw new InvalidDataException($"Reference WAV must be uncompressed 16-bit PCM: {wavPath}");

        int frameCount = dataBytes.Length / (2 * channels);
        float[] mono = new float[frameCount];
        for (int i = 0; i < frameCount; i++)
        {
            double sum = 0.0;
            int frameOffset = i * 2 * channels;
            for (int c = 0; c < channels; c++)
            {
                short s = BitConverter.ToInt16(dataBytes, frameOffset + c * 2);
                sum += s / 32768.0;
            }
            mono[i] = (float)(sum / channels);
        }
        return mono;
    }
}
