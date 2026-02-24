using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;

namespace SchoAI;

internal sealed class ConfigStore
{
    private readonly string _statePath;
    private readonly string _logPath;
    private readonly object _sync = new();

    internal ConfigState State { get; private set; }

    internal ConfigStore(string baseDirectory)
    {
        _statePath = Path.Combine(baseDirectory, "config_state.json");
        _logPath = Path.Combine(baseDirectory, "config_log.txt");
        State = Load();
    }

    internal void Update(Action<ConfigState> update, string summary)
    {
        lock (_sync)
        {
            update(State);
            Save();
            AppendLog(summary);
        }
    }

    private ConfigState Load()
    {
        try
        {
            if (File.Exists(_statePath))
            {
                var json = File.ReadAllText(_statePath);
                var loaded = JsonSerializer.Deserialize<ConfigState>(json);
                if (loaded != null) return loaded;
            }
        }
        catch
        {
            // ignore and fall back to defaults
        }

        return new ConfigState
        {
            SearchBaseUrl = "http://localhost:8080",
            OllamaBaseUrl = "http://localhost:11434",
            MaxWords = 120,
            Guidelines = new List<string>(),
            Announcements = new List<AnnouncementEntry>()
        };
    }

    private void Save()
    {
        var json = JsonSerializer.Serialize(State, new JsonSerializerOptions { WriteIndented = true });
        File.WriteAllText(_statePath, json);
    }

    private void AppendLog(string summary)
    {
        var line = $"{DateTime.UtcNow:O} | {summary}";
        File.AppendAllLines(_logPath, new[] { line });
    }
}

internal sealed class ConfigState
{
    public string SearchBaseUrl { get; set; } = "http://localhost:8080";
    public string OllamaBaseUrl { get; set; } = "http://localhost:11434";
    public int MaxWords { get; set; } = 120;
    public List<string> Guidelines { get; set; } = new();
    public List<AnnouncementEntry> Announcements { get; set; } = new();
    public string AppName { get; set; } = "SchoAI";
    public string IconPath { get; set; } = string.Empty;
    public List<string> BlockedSites { get; set; } = new();
}

internal sealed class AnnouncementEntry
{
    public string Text { get; set; } = string.Empty;
    public DateTime CreatedUtc { get; set; }
}
