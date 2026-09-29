using System.Text.Json;

namespace OracleSim.App;

/// <summary>学習の進み具合(合格した手順)を %LOCALAPPDATA%\OracleLearningSimulator\progress.json に保存する。</summary>
sealed class ProgressStore
{
    readonly string _path;
    public Dictionary<string, HashSet<int>> Done { get; private set; } = new();
    public string LastLesson { get; set; }

    sealed class Data
    {
        public Dictionary<string, List<int>> Done { get; set; } = new();
        public string LastLesson { get; set; }
    }

    public ProgressStore(string path = null)
    {
        _path = path ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "OracleLearningSimulator", "progress.json");
        Load();
    }

    void Load()
    {
        try
        {
            if (!File.Exists(_path)) return;
            var d = JsonSerializer.Deserialize<Data>(File.ReadAllText(_path));
            Done = d?.Done?.ToDictionary(kv => kv.Key, kv => kv.Value.ToHashSet()) ?? new();
            LastLesson = d?.LastLesson;
        }
        catch { Done = new(); }
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path));
            var d = new Data { Done = Done.ToDictionary(kv => kv.Key, kv => kv.Value.OrderBy(x => x).ToList()), LastLesson = LastLesson };
            File.WriteAllText(_path, JsonSerializer.Serialize(d, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch { /* 保存できなくても学習は続けられる */ }
    }

    public void Mark(string lessonId, int step)
    {
        if (!Done.TryGetValue(lessonId, out var set)) Done[lessonId] = set = new HashSet<int>();
        set.Add(step);
        Save();
    }

    public bool IsDone(string lessonId, int step) => Done.TryGetValue(lessonId, out var s) && s.Contains(step);
    public int CountDone(string lessonId) => Done.TryGetValue(lessonId, out var s) ? s.Count : 0;

    public void Reset()
    {
        Done.Clear();
        LastLesson = null;
        Save();
    }
}
