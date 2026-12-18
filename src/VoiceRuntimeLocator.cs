using System;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Threading;

namespace SuitAI;

/// <summary>
/// Resolves SuitAI voice profile assets (in mod's Voice\ folder) and the native sherpa-onnx Pocket TTS
/// runtime (%LOCALAPPDATA%\SuitAI\Voice\), plus optional one-click background installation.
/// </summary>
internal static class VoiceRuntimeLocator
{
    public const string ModelDirName = "sherpa-onnx-pocket-tts-int8-2026-01-26";
    private const string LibUrl = "https://github.com/k2-fsa/sherpa-onnx/releases/download/v2.0.4/sherpa-onnx-v2.0.4-win-x64-shared-MT-Release-lib.tar.bz2";
    private const string ModelUrl = "https://github.com/k2-fsa/sherpa-onnx/releases/download/tts-models/sherpa-onnx-pocket-tts-int8-2026-01-26.tar.bz2";

    private static readonly string[] RequiredModelFiles =
    {
        "lm_flow.int8.onnx",
        "lm_main.int8.onnx",
        "encoder.onnx",
        "decoder.int8.onnx",
        "text_conditioner.onnx",
        "vocab.json",
        "token_scores.json",
    };

    public static string DefaultRuntimeRoot =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SuitAI", "Voice");

    public static string ResolveRuntimeRoot(string configuredDir) =>
        string.IsNullOrWhiteSpace(configuredDir) ? DefaultRuntimeRoot : Path.GetFullPath(configuredDir.Trim());

    public static string ResolveProfileDir(string configuredProfileDir)
    {
        if (!string.IsNullOrWhiteSpace(configuredProfileDir))
            return Path.GetFullPath(configuredProfileDir.Trim());
        string asmDir = Path.GetDirectoryName(typeof(VoiceRuntimeLocator).Assembly.Location) ?? AppContext.BaseDirectory;
        return Path.Combine(asmDir, "Voice");
    }

    public static bool IsRuntimeInstalled(string runtimeRoot, out string libDir, out string modelDir, out string missingReason)
    {
        libDir = Path.Combine(runtimeRoot, "lib");
        modelDir = Path.Combine(runtimeRoot, ModelDirName);

        if (!File.Exists(Path.Combine(libDir, "onnxruntime.dll")) ||
            !File.Exists(Path.Combine(libDir, "sherpa-onnx-c-api.dll")))
        {
            missingReason = "Native sherpa-onnx DLLs not installed in " + libDir;
            return false;
        }

        foreach (string f in RequiredModelFiles)
        {
            if (!File.Exists(Path.Combine(modelDir, f)))
            {
                missingReason = "Missing Pocket TTS model file: " + f;
                return false;
            }
        }

        missingReason = null;
        return true;
    }

    public static void StartInstall(string runtimeRoot, Action<string> onProgress, Action<bool, string> onDone)
    {
        var thread = new Thread(() =>
        {
            string tempDir = Path.Combine(runtimeRoot, "_tmp_install");
            try
            {
                Directory.CreateDirectory(runtimeRoot);
                string libDir = Path.Combine(runtimeRoot, "lib");
                string modelDir = Path.Combine(runtimeRoot, ModelDirName);
                Directory.CreateDirectory(libDir);

                if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
                Directory.CreateDirectory(tempDir);

                using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(10) };

                if (!File.Exists(Path.Combine(libDir, "sherpa-onnx-c-api.dll")) ||
                    !File.Exists(Path.Combine(libDir, "onnxruntime.dll")))
                {
                    onProgress?.Invoke("Downloading sherpa-onnx native runtime (~8 MB)...");
                    string libArchive = Path.Combine(tempDir, "lib.tar.bz2");
                    DownloadFile(http, LibUrl, libArchive);

                    onProgress?.Invoke("Extracting native runtime DLLs...");
                    string libExtract = Path.Combine(tempDir, "lib_extract");
                    Directory.CreateDirectory(libExtract);
                    RunTarExtract(libArchive, libExtract);

                    CopyNamedFile(libExtract, "onnxruntime.dll", Path.Combine(libDir, "onnxruntime.dll"));
                    CopyNamedFile(libExtract, "sherpa-onnx-c-api.dll", Path.Combine(libDir, "sherpa-onnx-c-api.dll"));
                }

                if (!File.Exists(Path.Combine(modelDir, "lm_main.int8.onnx")))
                {
                    onProgress?.Invoke("Downloading Pocket TTS voice model (~94 MB)...");
                    string modelArchive = Path.Combine(tempDir, "model.tar.bz2");
                    DownloadFile(http, ModelUrl, modelArchive);

                    onProgress?.Invoke("Extracting Pocket TTS voice model...");
                    string modelExtract = Path.Combine(tempDir, "model_extract");
                    Directory.CreateDirectory(modelExtract);
                    RunTarExtract(modelArchive, modelExtract);

                    string extractedModelDir = Path.Combine(modelExtract, ModelDirName);
                    if (!File.Exists(Path.Combine(extractedModelDir, "lm_main.int8.onnx")))
                        throw new InvalidOperationException("Extracted Pocket TTS archive is missing lm_main.int8.onnx.");

                    if (Directory.Exists(modelDir)) Directory.Delete(modelDir, true);
                    Directory.Move(extractedModelDir, modelDir);
                }

                onProgress?.Invoke("Voice pack installed.");
                onDone?.Invoke(true, "Ready");
            }
            catch (Exception e)
            {
                onDone?.Invoke(false, e.Message);
            }
            finally
            {
                try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true); }
                catch { }
            }
        })
        {
            IsBackground = true,
            Name = "SuitAI-VoiceInstaller"
        };
        thread.Start();
    }

    private static void DownloadFile(HttpClient http, string url, string destPath)
    {
        using var resp = http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead).GetAwaiter().GetResult();
        resp.EnsureSuccessStatusCode();
        using var src = resp.Content.ReadAsStreamAsync().GetAwaiter().GetResult();
        using var dst = File.Create(destPath);
        src.CopyTo(dst);
    }

    private static void RunTarExtract(string archivePath, string destDir)
    {
        var psi = new ProcessStartInfo
        {
            FileName = "tar",
            Arguments = $"-xjf \"{archivePath}\" -C \"{destDir}\"",
            CreateNoWindow = true,
            UseShellExecute = false,
            RedirectStandardError = true,
        };
        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start tar.exe.");
        string err = proc.StandardError.ReadToEnd();
        proc.WaitForExit();
        if (proc.ExitCode != 0)
            throw new InvalidOperationException($"tar failed ({proc.ExitCode}): {err}");
    }

    private static void CopyNamedFile(string searchRoot, string fileName, string destPath)
    {
        string[] matches = Directory.GetFiles(searchRoot, fileName, SearchOption.AllDirectories);
        if (matches.Length == 0)
            throw new FileNotFoundException($"Could not find {fileName} in extracted archive.");
        File.Copy(matches[0], destPath, true);
    }
}
