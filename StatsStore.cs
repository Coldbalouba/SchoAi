using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace SchoAI;

internal sealed class StatsStore
{
    private readonly string _statsPath;
    private readonly object _sync = new();

    internal StatsStore(string baseDirectory)
    {
        _statsPath = Path.Combine(baseDirectory, "stats.json");
    }

    internal StatsData GetStats()
    {
        lock (_sync)
        {
            return Load();
        }
    }

    internal void RecordChat(string clientIp)
    {
        lock (_sync)
        {
            var stats = Load();
            stats.TotalMessages++;
            stats.LastActivityUtc = DateTime.UtcNow;
            
            if (!stats.UniqueClients.Contains(clientIp))
            {
                stats.UniqueClients.Add(clientIp);
            }
            
            Save(stats);
        }
    }

    internal void RecordSession(string clientIp)
    {
        lock (_sync)
        {
            var stats = Load();
            stats.TotalSessions++;
            stats.LastActivityUtc = DateTime.UtcNow;
            
            if (!stats.UniqueClients.Contains(clientIp))
            {
                stats.UniqueClients.Add(clientIp);
            }
            
            Save(stats);
        }
    }

    private StatsData Load()
    {
        try
        {
            if (File.Exists(_statsPath))
            {
                var json = File.ReadAllText(_statsPath);
                var loaded = JsonSerializer.Deserialize<StatsData>(json);
                if (loaded != null) return loaded;
            }
        }
        catch
        {
            // ignore and fall back to defaults
        }

        return new StatsData
        {
            TotalMessages = 0,
            TotalSessions = 0,
            UniqueClients = new List<string>(),
            FirstActivityUtc = DateTime.UtcNow,
            LastActivityUtc = DateTime.UtcNow
        };
    }

    private void Save(StatsData stats)
    {
        try
        {
            var json = JsonSerializer.Serialize(stats, new JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(_statsPath, json);
        }
        catch
        {
            // ignore save errors
        }
    }
}

internal sealed class StatsData
{
    public long TotalMessages { get; set; }
    public long TotalSessions { get; set; }
    public List<string> UniqueClients { get; set; } = new();
    public DateTime FirstActivityUtc { get; set; }
    public DateTime LastActivityUtc { get; set; }
}
