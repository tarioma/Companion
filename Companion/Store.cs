using System.Text.Json;

namespace Companion;

/// <summary>
/// JSON-хранилище состояния. Все записи обёрнуты в try/catch:
/// при сбое файла приложение продолжает работать в памяти,
/// переписка не теряется из-за внешних сервисов.
/// </summary>
public class StoreService
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    private readonly string _path;
    private readonly TimeSpan _storyInterval;
    private readonly object _lock = new();
    private Store _store = new();

    public Store Store => _store;

    public StoreService(IConfiguration config, IWebHostEnvironment env)
    {
        var dir = Path.Combine(env.ContentRootPath, "data");
        Directory.CreateDirectory(dir);
        _path = Path.Combine(dir, "companion.json");
        var hours = config.GetValue("Persona:StoryAdvanceHours", 2.0);
        _storyInterval = TimeSpan.FromHours(hours);
    }

    public void Initialize()
    {
        lock (_lock)
        {
            if (File.Exists(_path))
            {
                try
                {
                    var json = File.ReadAllText(_path);
                    var loaded = JsonSerializer.Deserialize<Store>(json, JsonOpts);
                    if (loaded != null)
                    {
                        _store = loaded;
                        EnsureSeeded();
                        return;
                    }
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"[store] не удалось прочитать {_path}: {ex.Message}. Стартуем с чистого состояния.");
                }
            }
            Seed();
            Save();
        }
    }

    /// <summary>При первом запуске (или если истории потерялись) создаём шаблоны и стартовые факты.</summary>
    private void EnsureSeeded()
    {
        if (_store.Stories.Count == 0)
        {
            foreach (var t in Persona.StoryTemplates)
            {
                _store.Stories.Add(new Story
                {
                    Id = t.Id,
                    Title = t.Title,
                    Friend = t.Friend,
                    Stage = 0,
                    Done = false,
                    Stages = t.Stages.Select(s => new StoryStage { Text = s.Text, MoodDelta = s.MoodDelta, MoodReason = s.MoodReason }).ToList(),
                });
            }
        }
        if (_store.PersonaFacts.Count == 0)
            _store.PersonaFacts.AddRange(Persona.SeedPersonaFacts.Select(f => new Fact { Text = f.Text, CreatedAt = f.CreatedAt }));
        if (_store.FriendFacts.Count == 0)
            _store.FriendFacts.AddRange(Persona.SeedFriendFacts.Select(f => new Fact { Text = f.Text, Friend = f.Friend, CreatedAt = f.CreatedAt }));
        if (_store.Mood == null) _store.Mood = new MoodState();
        if (_store.Preferences == null) _store.Preferences = new Preferences();
    }

    private void Seed()
    {
        _store = new Store();
        EnsureSeeded();
    }

    public void Save()
    {
        lock (_lock)
        {
            try
            {
                var json = JsonSerializer.Serialize(_store, JsonOpts);
                var tmp = _path + ".tmp";
                File.WriteAllText(tmp, json);
                File.Move(tmp, _path, overwrite: true);
            }
            catch (Exception ex)
            {
                // Хранилище недоступно — данные остаются в памяти, приложение живёт дальше.
                Console.WriteLine($"[store] не удалось сохранить {_path}: {ex.Message}");
            }
        }
    }

    /// <summary>
    /// Продвигает истории персоны, если с прошлого события прошло достаточно времени.
    /// Каждое событие меняет настроение и попадает в журнал — связь «событие → настроение» явная.
    /// </summary>
    public void AdvanceStoriesIfDue()
    {
        var changed = false;
        lock (_lock)
        {
            var now = DateTimeOffset.Now;
            if (now - _store.LastStoryAdvance < _storyInterval) return;

            var story = _store.Stories.FirstOrDefault(s => !s.Done);
            if (story == null) return;

            var stage = story.Stages[story.Stage];
            story.Stage++;
            if (story.Stage >= story.Stages.Count) story.Done = true;

            _store.LifeEvents.Add(new LifeEvent
            {
                At = now,
                StoryTitle = story.Title,
                Text = stage.Text,
                MoodDelta = stage.MoodDelta,
            });
            if (_store.LifeEvents.Count > 50) _store.LifeEvents.RemoveRange(0, _store.LifeEvents.Count - 50);

            ApplyMood(stage.MoodDelta, stage.MoodReason, now);
            _store.LastStoryAdvance = now;
            changed = true;
        }
        if (changed) Save();
    }

    /// <summary>Меняет настроение и пишет причину в журнал. Вызывается и от событий, и от разговора.</summary>
    public void ApplyMood(double delta, string reason, DateTimeOffset at)
    {
        if (delta == 0 && string.IsNullOrEmpty(reason)) return;
        var mood = _store.Mood;
        mood.Valence = Math.Clamp(mood.Valence + delta, -100, 100);
        if (!string.IsNullOrWhiteSpace(reason)) mood.Reason = reason;
        mood.UpdatedAt = at;
        mood.Log.Add(new MoodEvent { At = at, Delta = delta, Reason = reason });
        if (mood.Log.Count > 30) mood.Log.RemoveRange(0, mood.Log.Count - 30);
    }

    /// <summary>Добавляет факт, если похожего ещё нет. Возвращает true, если факт новый.</summary>
    public bool TryAddFact(List<Fact> list, string text, string? friend, int cap)
    {
        var clean = Normalize(text);
        if (clean.Length < 4) return false;
        var exists = list.Any(f =>
        {
            var n = Normalize(f.Text);
            return n.Contains(clean) || (clean.Length > 12 && clean.Contains(n));
        });
        if (exists) return false;
        list.Add(new Fact { Text = text.Trim(), Friend = friend });
        if (list.Count > cap) list.RemoveRange(0, list.Count - cap);
        return true;
    }

    private static string Normalize(string s) =>
        string.Join(' ', s.ToLowerInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries));
}
