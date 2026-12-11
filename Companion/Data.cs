namespace Companion;

/// <summary>Запись переписки (роль + текст + время).</summary>
public class ChatEntry
{
    public string Role { get; set; } = ""; // "user" | "assistant"
    public string Content { get; set; } = "";
    public DateTimeOffset At { get; set; } = DateTimeOffset.Now;
}

/// <summary>Важный факт. Friend != null — факт о друге персоны.</summary>
public class Fact
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..8];
    public string Text { get; set; } = "";
    public string? Friend { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.Now;
}

/// <summary>Запись в журнале изменений настроения.</summary>
public class MoodEvent
{
    public DateTimeOffset At { get; set; }
    public double Delta { get; set; }
    public string Reason { get; set; } = "";
}

/// <summary>
/// Текущее настроение: одно числовое значение valence (-100..100).
/// Энергия выводится из него, чтобы не плодить параметры.
/// </summary>
public class MoodState
{
    public double Valence { get; set; } = 15;
    public string Reason { get; set; } = "Аня в хорошем настроении: утренняя пробежка и планы на вечер";
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.Now;
    public List<MoodEvent> Log { get; set; } = new();

    public double Energy => Math.Clamp(50 + Valence / 2, 5, 95);
}

/// <summary>Один этап истории персоны.</summary>
public class StoryStage
{
    public string Text { get; set; } = "";
    public double MoodDelta { get; set; }
    public string MoodReason { get; set; } = "";
}

/// <summary>Собственная история персоны, развивающаяся между разговорами.</summary>
public class Story
{
    public string Id { get; set; } = "";
    public string Title { get; set; } = "";
    public string Friend { get; set; } = ""; // пусто — история без конкретного друга
    public int Stage { get; set; }           // сколько этапов уже пройдено
    public bool Done { get; set; }
    public List<StoryStage> Stages { get; set; } = new();
}

/// <summary>Событие жизни, произошедшее между разговорами.</summary>
public class LifeEvent
{
    public DateTimeOffset At { get; set; }
    public string StoryTitle { get; set; } = "";
    public string Text { get; set; } = "";
    public double MoodDelta { get; set; }
}

/// <summary>Обратная связь пользователя: меняет только стиль, не личность.</summary>
public class Preferences
{
    public string Style { get; set; } = "дружеский";
    public string Humor { get; set; } = "умеренно";
    public string Initiative { get; set; } = "средняя";
    public string Length { get; set; } = "обычно";

    public static readonly string[] Styles = ["дружеский", "нейтральный", "формальный"];
    public static readonly string[] Humors = ["выкл", "умеренно", "максимум"];
    public static readonly string[] Initiatives = ["низкая", "средняя", "высокая"];
    public static readonly string[] Lengths = ["кратко", "обычно", "подробно"];
}

/// <summary>Всё сохраняемое состояние. Хранится в JSON-файле.</summary>
public class Store
{
    public List<ChatEntry> History { get; set; } = new();
    public List<Fact> UserFacts { get; set; } = new();
    public List<Fact> PersonaFacts { get; set; } = new();
    public List<Fact> FriendFacts { get; set; } = new();
    public MoodState Mood { get; set; } = new();
    public List<Story> Stories { get; set; } = new();
    public List<LifeEvent> LifeEvents { get; set; } = new();
    public Preferences Preferences { get; set; } = new();
    public DateTimeOffset LastStoryAdvance { get; set; } = DateTimeOffset.MinValue;
}
