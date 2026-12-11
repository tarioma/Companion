using Companion;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddSingleton<StoreService>();
builder.Services.AddSingleton<NewsService>();
builder.Services.AddSingleton<LlmService>();

var app = builder.Build();

app.UseDefaultFiles();
app.UseStaticFiles();

var store = app.Services.GetRequiredService<StoreService>();
store.Initialize();

var news = app.Services.GetRequiredService<NewsService>();
var llm = app.Services.GetRequiredService<LlmService>();

// ---------- Состояние персоны ----------

app.MapGet("/api/state", () =>
{
    store.AdvanceStoriesIfDue(); // между разговорами истории развиваются сами
    var s = store.Store;
    var mood = s.Mood;

    return Results.Json(new
    {
        persona = new
        {
            name = Persona.Name,
            age = Persona.Age,
            city = Persona.City,
            country = Persona.Country,
            role = Persona.Role,
            tagline = Persona.Tagline,
            friends = Persona.Friends.Select(f => new { name = f.Name, role = f.Role, bio = f.Bio }),
        },
        mood = new
        {
            valence = mood.Valence,
            energy = mood.Energy,
            label = LlmService.MoodLabel(mood.Valence),
            reason = mood.Reason,
            updatedAt = mood.UpdatedAt,
            log = mood.Log.TakeLast(10).Reverse().Select(e => new { at = e.At, delta = e.Delta, reason = e.Reason }),
        },
        stories = s.Stories.Select(st => new
        {
            id = st.Id,
            title = st.Title,
            friend = st.Friend,
            stage = st.Stage,
            total = st.Stages.Count,
            done = st.Done,
            current = st.Done ? "история завершена" : st.Stages[Math.Min(st.Stage, st.Stages.Count - 1)].Text,
        }),
        lifeEvents = s.LifeEvents.TakeLast(5).Reverse()
            .Select(e => new { at = e.At, storyTitle = e.StoryTitle, text = e.Text, moodDelta = e.MoodDelta }),
        preferences = s.Preferences,
        facts = new
        {
            user = s.UserFacts.TakeLast(30).Reverse().Select(f => new { text = f.Text, at = f.CreatedAt }),
            persona = s.PersonaFacts.TakeLast(30).Reverse().Select(f => new { text = f.Text, at = f.CreatedAt }),
            friends = s.FriendFacts.GroupBy(f => f.Friend ?? "?")
                .ToDictionary(g => g.Key, g => g.TakeLast(10).Reverse().Select(f => new { text = f.Text, at = f.CreatedAt }).ToList()),
        },
        demo = llm.DemoMode,
        model = llm.Model,
        serverTime = DateTimeOffset.Now,
    });
});

// ---------- Переписка ----------

app.MapGet("/api/chat/history", () =>
{
    var s = store.Store;
    return Results.Json(s.History.Select(e => new { role = e.Role, content = e.Content, at = e.At }));
});

app.MapPost("/api/chat", async (ChatRequest req, CancellationToken ct) =>
{
    var text = req.Text?.Trim();
    if (string.IsNullOrEmpty(text))
        return Results.BadRequest(new { error = "Пустое сообщение" });
    if (text.Length > 4000)
        return Results.BadRequest(new { error = "Сообщение слишком длинное" });

    var s = store.Store;

    // Защита от дублей при повторной отправке после ошибки
    var last = s.History.LastOrDefault();
    var isRetry = last is { Role: "user" } && last.Content == text;
    if (!isRetry)
    {
        s.History.Add(new ChatEntry { Role = "user", Content = text });
        if (s.History.Count > 500) s.History.RemoveRange(0, s.History.Count - 500);
        store.Save();
    }

    string reply;
    try
    {
        reply = await llm.GetReplyAsync(text, news, ct);
    }
    catch (Exception ex)
    {
        Console.WriteLine($"[chat] ошибка LLM: {ex.Message}");
        // Переписка сохранена — ошибка только в ответе ассистента.
        return Results.Json(new { error = $"Не удалось получить ответ: {ex.Message}" }, statusCode: 502);
    }

    s.History.Add(new ChatEntry { Role = "assistant", Content = reply });
    if (s.History.Count > 500) s.History.RemoveRange(0, s.History.Count - 500);

    try
    {
        await llm.ReflectAsync(text, reply, ct);
    }
    catch (Exception ex)
    {
        Console.WriteLine($"[chat] рефлексия: {ex.Message}");
    }

    store.Save();

    var mood = s.Mood;
    return Results.Json(new
    {
        reply,
        mood = new
        {
            valence = mood.Valence,
            energy = mood.Energy,
            label = LlmService.MoodLabel(mood.Valence),
            reason = mood.Reason,
            updatedAt = mood.UpdatedAt,
            log = mood.Log.TakeLast(10).Reverse().Select(e => new { at = e.At, delta = e.Delta, reason = e.Reason }),
        },
        demo = llm.DemoMode,
    });
});

// ---------- Новости ----------

app.MapGet("/api/news", async (bool? refresh) =>
{
    var result = await news.GetAsync(force: refresh == true);
    return Results.Json(new
    {
        items = result.Items.Select(i => new
        {
            title = i.Title,
            source = i.Source,
            link = i.Link,
            published = i.Published,
        }),
        fetchedAt = result.FetchedAt,
        error = result.Error,
    });
});

// ---------- Обратная связь: стиль общения ----------

app.MapPut("/api/preferences", (PrefsRequest req) =>
{
    var p = store.Store.Preferences;
    if (req.Style is { } st && Preferences.Styles.Contains(st)) p.Style = st;
    if (req.Humor is { } hu && Preferences.Humors.Contains(hu)) p.Humor = hu;
    if (req.Initiative is { } ini && Preferences.Initiatives.Contains(ini)) p.Initiative = ini;
    if (req.Length is { } le && Preferences.Lengths.Contains(le)) p.Length = le;
    store.Save();
    return Results.Json(p);
});

app.MapPost("/api/preferences/reset", () =>
{
    store.Store.Preferences = new Preferences();
    store.Save();
    return Results.Json(store.Store.Preferences);
});

app.Run();

public record ChatRequest(string? Text);
public record PrefsRequest(string? Style, string? Humor, string? Initiative, string? Length);
