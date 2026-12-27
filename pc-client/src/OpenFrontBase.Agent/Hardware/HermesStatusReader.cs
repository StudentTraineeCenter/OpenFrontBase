using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using OpenFrontBase.Agent.Models;

namespace OpenFrontBase.Agent.Hardware;

/// <summary>
/// CZ: Čtenář lokálního stavu Hermes Agenta a lokálních LLM pro Windows i Linux.
/// EN: Local Hermes Agent and local LLM status reader for Windows and Linux.
/// </summary>
public static class HermesStatusReader {
    private static readonly AgentStats _mergedStats = new() {
        Active = false,
        Name = "-",
        Status = "Waiting for Agent",
        Tool = "-",
        TokensPerSecond = 0.0,
        MemoryUsageMb = 0,
        ContextWindow = "-"
    };
    private static DateTime _lastActiveTime = DateTime.MinValue;
    private static DateTime _lastHttpUpdateUtc = DateTime.MinValue;
    private static DateTime _lastFileWriteUtc = DateTime.MinValue;
    private static readonly object _lock = new();
    private static readonly HttpClient _httpClient = new(new HttpClientHandler { UseProxy = false }) {
        Timeout = TimeSpan.FromMilliseconds(500)
    };

    static HermesStatusReader() {
        StartLocalHttpServer();
        StartLocalLlmMonitor();
    }

    private static void StartLocalHttpServer() {
        try {
            var listener = new HttpListener();
            listener.Prefixes.Add("http://127.0.0.1:28888/");
            listener.Start();

            Task.Run(async () => {
                while (listener.IsListening) {
                    try {
                        var ctx = await listener.GetContextAsync();
                        if (ctx.Request.HttpMethod == "POST") {
                            using var reader = new StreamReader(ctx.Request.InputStream, ctx.Request.ContentEncoding);
                            string body = await reader.ReadToEndAsync();
                            var stats = JsonSerializer.Deserialize<AgentStats>(body);
                            if (stats != null) {
                                MergeStats(stats, fromHttp: true);
                            }
                            ctx.Response.StatusCode = 200;
                        }
                        else {
                            ctx.Response.StatusCode = 200;
                            byte[] ok = "OK"u8.ToArray();
                            await ctx.Response.OutputStream.WriteAsync(ok);
                        }
                        ctx.Response.Close();
                    }
                    catch {
                        // Ignorujeme chyby jednotlivých spojení
                    }
                }
            });
        }
        catch {
            // Port již může být obsazen nebo nedostupný
        }
    }

    /// <summary>
    /// CZ: Monitoruje lokální LLM (LM Studio / Ollama) na pozadí a zjišťuje model, kontext a obsazenou RAM/VRAM.
    /// </summary>
    private static void StartLocalLlmMonitor() {
        Task.Run(async () => {
            while (true) {
                try {
                    await CheckLocalLmStudioAsync();
                    await CheckLocalOllamaAsync();
                }
                catch {
                    // Ignorujeme chyby monitoru
                }
                await Task.Delay(3000);
            }
        });
    }

    private static async Task CheckLocalLmStudioAsync() {
        string[] endpoints = ["http://127.0.0.1:1234/api/v0/models", "http://localhost:1234/api/v0/models"];
        foreach (var ep in endpoints) {
            try {
                var resp = await _httpClient.GetStringAsync(ep);
                using var doc = JsonDocument.Parse(resp);
                if (!doc.RootElement.TryGetProperty("data", out var models) || models.ValueKind != JsonValueKind.Array) {
                    return;
                }

                foreach (var m in models.EnumerateArray()) {
                    string state = m.TryGetProperty("state", out var st) ? st.GetString() ?? "" : "";
                    if (!string.Equals(state, "loaded", StringComparison.OrdinalIgnoreCase)) {
                        continue;
                    }

                    string modelName = m.TryGetProperty("id", out var idEl) ? idEl.GetString() ?? "" : "";
                    int loadedCtx = m.TryGetProperty("loaded_context_length", out var lc) && lc.ValueKind == JsonValueKind.Number ? lc.GetInt32() : 0;
                    int maxCtx = m.TryGetProperty("max_context_length", out var mc) && mc.ValueKind == JsonValueKind.Number ? mc.GetInt32() : 0;
                    int effectiveCtx = loadedCtx > 0 ? loadedCtx : maxCtx;

                    lock (_lock) {
                        if ((string.IsNullOrEmpty(_mergedStats.Name) || _mergedStats.Name == "-" || _mergedStats.Name == "Hermes Agent") && !string.IsNullOrEmpty(modelName)) {
                            _mergedStats.Name = modelName;
                        }
                        if ((string.IsNullOrEmpty(_mergedStats.ContextWindow) || _mergedStats.ContextWindow == "-") && effectiveCtx > 0) {
                            _mergedStats.ContextWindow = effectiveCtx >= 1024 && effectiveCtx % 1024 == 0
                                ? $"0 / {effectiveCtx / 1024}K"
                                : (effectiveCtx >= 1000 ? $"0 / {effectiveCtx / 1000}K" : $"0 / {effectiveCtx}");
                        }
                    }
                    return;
                }
                return;
            }
            catch {
                // LM Studio API neběží
            }
        }
    }

    private static async Task CheckLocalOllamaAsync() {
        string[] endpoints = ["http://127.0.0.1:11434/api/ps", "http://localhost:11434/api/ps"];
        foreach (var ep in endpoints) {
            try {
                var resp = await _httpClient.GetStringAsync(ep);
                using var doc = JsonDocument.Parse(resp);
                if (doc.RootElement.TryGetProperty("models", out var models) && models.GetArrayLength() > 0) {
                    var m = models[0];
                    string modelName = m.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "";
                    long sizeBytes = m.TryGetProperty("size", out var s) ? s.GetInt64() : 0;
                    int ctxLen = m.TryGetProperty("context_length", out var c) ? c.GetInt32() : 0;

                    int memMb = (int)(sizeBytes / (1024 * 1024));
                    if (memMb > 0) {
                        lock (_lock) {
                            if (_mergedStats.MemoryUsageMb < memMb) {
                                _mergedStats.MemoryUsageMb = memMb;
                            }
                            if ((string.IsNullOrEmpty(_mergedStats.Name) || _mergedStats.Name == "-" || _mergedStats.Name == "Hermes Agent") && !string.IsNullOrEmpty(modelName)) {
                                _mergedStats.Name = modelName;
                            }
                            if ((string.IsNullOrEmpty(_mergedStats.ContextWindow) || _mergedStats.ContextWindow == "-") && ctxLen > 0) {
                                _mergedStats.ContextWindow = ctxLen >= 1000 ? $"{ctxLen / 1000}K" : ctxLen.ToString();
                            }
                        }
                    }
                    return;
                }
            }
            catch {
                // Endpoint neběží
            }
        }
    }

    /// <summary>
    /// CZ: Bezpečně sloučí nově příchozí data se stávajícími. Prázdné hodnoty nepřemazávají stávající.
    /// </summary>
    private static void MergeStats(AgentStats incoming, bool fromHttp = false) {
        if (incoming == null) return;
        lock (_lock) {
            DateTime nowUtc = DateTime.UtcNow;
            _lastActiveTime = nowUtc;
            if (fromHttp) {
                _lastHttpUpdateUtc = nowUtc;
            }
            _mergedStats.Active = incoming.Active;

            if (!string.IsNullOrWhiteSpace(incoming.Name) && incoming.Name != "-")
                _mergedStats.Name = incoming.Name.Trim();

            if (!string.IsNullOrWhiteSpace(incoming.Status) && incoming.Status != "-")
                _mergedStats.Status = incoming.Status.Trim();

            if (!string.IsNullOrWhiteSpace(incoming.Tool) && incoming.Tool != "-")
                _mergedStats.Tool = incoming.Tool.Trim();

            if (!string.IsNullOrWhiteSpace(incoming.ContextWindow) && incoming.ContextWindow != "-")
                _mergedStats.ContextWindow = incoming.ContextWindow.Trim();

            if (incoming.TokensPerSecond > 0.05)
                _mergedStats.TokensPerSecond = incoming.TokensPerSecond;

            if (incoming.MemoryUsageMb > 0) {
                // Ochrana proti dočasnému probliknutí paměti samostatného Python procesu (~270 MB),
                // pokud už víme, že běží model LLM s pamětí > 1 GB.
                if (_mergedStats.MemoryUsageMb >= 1024 && incoming.MemoryUsageMb < 1024) {
                    // Ignorujeme dočasný propad na CLI wrapper
                } else {
                    _mergedStats.MemoryUsageMb = incoming.MemoryUsageMb;
                }
            }
        }
    }

    public static AgentStats ReadStatus() {
        // Zkontrolujeme sdílené soubory a vybereme nejnovější, který není starší než poslední HTTP update
        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string[] possibleStatusFiles = [
            Environment.GetEnvironmentVariable("HERMES_STATUS_FILE") ?? string.Empty,
            string.IsNullOrEmpty(localAppData) ? string.Empty : Path.Combine(localAppData, "hermes", "status.json"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".hermes", "status.json"),
            Path.Combine(Path.GetTempPath(), "hermes_status.json"),
            "/tmp/hermes_status.json"
        ];

        string? newestPath = null;
        DateTime newestWriteUtc = DateTime.MinValue;
        DateTime nowUtc = DateTime.UtcNow;

        foreach (var path in possibleStatusFiles) {
            if (string.IsNullOrEmpty(path)) continue;

            try {
                if (File.Exists(path)) {
                    var lastWrite = File.GetLastWriteTimeUtc(path);
                    if ((nowUtc - lastWrite).TotalSeconds <= 60 && lastWrite > newestWriteUtc) {
                        newestWriteUtc = lastWrite;
                        newestPath = path;
                    }
                }
            }
            catch {
                // Ignorujeme chyby čtení metadat souboru
            }
        }

        if (newestPath != null) {
            bool shouldReadFile;
            lock (_lock) {
                shouldReadFile = newestWriteUtc > _lastFileWriteUtc && newestWriteUtc > _lastHttpUpdateUtc;
            }

            if (shouldReadFile) {
                try {
                    using var fs = new FileStream(newestPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    using var reader = new StreamReader(fs, Encoding.UTF8);
                    string json = reader.ReadToEnd();

                    var stats = JsonSerializer.Deserialize<AgentStats>(json);
                    if (stats != null) {
                        lock (_lock) {
                            _lastFileWriteUtc = newestWriteUtc;
                        }
                        MergeStats(stats, fromHttp: false);
                    }
                }
                catch {
                    // Ignorujeme chyby čtení ze souboru
                }
            }
        }

        lock (_lock) {
            if (_lastActiveTime != DateTime.MinValue && (DateTime.UtcNow - _lastActiveTime).TotalSeconds > 60) {
                if (_mergedStats.Status != "Offline") {
                    _mergedStats.Status = "Idle (Stale)";
                }
            }

            return new AgentStats {
                Active = _mergedStats.Active,
                Name = _mergedStats.Name,
                Status = _mergedStats.Status,
                Tool = _mergedStats.Tool,
                TokensPerSecond = _mergedStats.TokensPerSecond,
                MemoryUsageMb = _mergedStats.MemoryUsageMb,
                ContextWindow = _mergedStats.ContextWindow
            };
        }
    }
}
