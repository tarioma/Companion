using System.Text;
using System.Text.Json;
using Microsoft.Extensions.AI;
using OpenAI;
using System.ClientModel;

namespace Companion;

/// <summary>
/// Работа с LLM через Microsoft.Extensions.AI (IChatClient).
/// Если ключ не задан — демо-режим: интерфейс и вся логика работают,
/// ответы генерируются локально по правилам.
/// </summary>
public class LlmService
{
    private readonly IChatClient? _chat;
    private readonly StoreService _store;

    public bool DemoMode => _chat == null;
    public string Model { get; }

    public LlmService(IConfiguration config, StoreService store)
    {
        _store = store;
        var apiKey = config["AI:ApiKey"];
        var baseUrl = config["AI:BaseUrl"] ?? "https://openrouter.ai/api/v1";
        Model = config["AI:Model"] ?? "openai/gpt-4o-mini";

        if (string.IsNullOrWhiteSpace(apiKey))
        {
            Console.WriteLine("[llm] AI:ApiKey не задан — демо-режим.");
            return;
        }

        try
        {
            var client = new OpenAIClient(
                new ApiKeyCredential(apiKey),
                new OpenAIClientOptions { Endpoint = new Uri(baseUrl) });
            _chat = client.GetChatClient(Model).AsIChatClient();
            Console.WriteLine($"[llm] подключено: {baseUrl}, модель {Model}");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[llm] ошибка инициализации: {ex.Message}. Демо-режим.");
            _chat = null;
        }
    }

    // ---------- Основной ответ ----------

    public async Task<string> GetReplyAsync(string userText, NewsService news, CancellationToken ct = default)
    {
        var store = _store.Store;

        if (_chat == null)
            return DemoReply(userText, store);

        var systemPrompt = await BuildSystemPromptAsync(store, news);

        var messages = new List<ChatMessage> { new(ChatRole.System, systemPrompt) };
        foreach (var e in store.History.TakeLast(30))
            messages.Add(new ChatMessage(e.Role == "user" ? ChatRole.User : ChatRole.Assistant, e.Content));

        var response = await _chat.GetResponseAsync(messages, cancellationToken: ct);
        var text = response.Text?.Trim();
        return string.IsNullOrWhiteSpace(text) ? "Хм, что-то я зависла. Повтори, пожалуйста?" : text;
    }

    // ---------- «Рефлексия»: факты и настроение после ответа ----------

    public async Task ReflectAsync(string userText, string reply, CancellationToken ct = default)
    {
        if (_chat == null) return; // в демо-режиме настроение не двигаем от чата

        var store = _store.Store;
        var prompt = $$"""
            Ты — аналитик диалога. Проанализируй реплику пользователя и ответ ассистента.
            Пользователь: "{{userText}}"
            Ассистент: "{{reply}}"

            Верни ТОЛЬКО JSON-объект (без пояснений, без markdown):
            {
              "userEmotion": "радость|грусть|стресс|злость|усталость|волнение|нейтрально",
              "tone": "тёплый|нейтральный|конфликтный",
              "moodDelta": число от -10 до 10,
              "moodReason": "краткая причина по-русски, как разговор повлиял на настроение ассистента",
              "userFacts": ["новые важные факты о пользователе — только то, что явно прозвучало"],
              "personaFacts": ["важные факты о самом ассистенте, которые стоит запомнить"],
              "friendFacts": [{"friend": "имя друга", "fact": "факт о друге"}]
            }

            Правила: не выдумывай факты; если нового нет — пустые массивы;
            moodDelta — как этот разговор мог повлиять на настроение ассистента (тёплый разговор +, конфликт -).
            """;

        try
        {
            var messages = new List<ChatMessage> { new(ChatRole.User, prompt) };
            var response = await _chat.GetResponseAsync(messages, cancellationToken: ct);
            var json = ExtractJson(response.Text ?? "");
            if (json == null) return;

            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            var delta = root.TryGetProperty("moodDelta", out var d) && d.TryGetDouble(out var dv)
                ? Math.Clamp(dv, -10, 10) : 0;
            var reason = root.TryGetProperty("moodReason", out var r) ? r.GetString() ?? "" : "";
            var tone = root.TryGetProperty("tone", out var t) ? t.GetString() ?? "нейтральный" : "нейтральный";

            // Тон разговора влияет на настроение, даже если moodDelta = 0
            if (delta == 0)
            {
                delta = tone switch { "тёплый" => 2, "конфликтный" => -3, _ => 0 };
                if (delta != 0) reason = $"Разговор был {(tone == "тёплый" ? "тёплым" : "напряжённым")}";
            }
            if (delta != 0 || !string.IsNullOrWhiteSpace(reason))
                _store.ApplyMood(delta, reason, DateTimeOffset.Now);

            if (root.TryGetProperty("userFacts", out var uf) && uf.ValueKind == JsonValueKind.Array)
                foreach (var f in uf.EnumerateArray())
                    if (f.GetString() is { } s) _store.TryAddFact(store.UserFacts, s, null, 60);

            if (root.TryGetProperty("personaFacts", out var pf) && pf.ValueKind == JsonValueKind.Array)
                foreach (var f in pf.EnumerateArray())
                    if (f.GetString() is { } s) _store.TryAddFact(store.PersonaFacts, s, null, 40);

            if (root.TryGetProperty("friendFacts", out var ff) && ff.ValueKind == JsonValueKind.Array)
                foreach (var item in ff.EnumerateArray())
                {
                    var friend = item.TryGetProperty("friend", out var fr) ? fr.GetString() : null;
                    var fact = item.TryGetProperty("fact", out var fa) ? fa.GetString() : null;
                    if (!string.IsNullOrWhiteSpace(friend) && !string.IsNullOrWhiteSpace(fact))
                        _store.TryAddFact(store.FriendFacts, fact, friend, 40);
                }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[llm] рефлексия не удалась: {ex.Message}");
        }
    }

    // ---------- Системный промпт ----------

    private async Task<string> BuildSystemPromptAsync(Store store, NewsService news)
    {
        var sb = new StringBuilder();
        var p = store.Preferences;

        sb.AppendLine($"Ты — {Persona.Name}, {Persona.Age} лет, живёшь в {Persona.City}, {Persona.Country}. {Persona.Role}.");
        sb.AppendLine(Persona.Bio);
        sb.AppendLine();

        sb.AppendLine("Твои друзья:");
        foreach (var f in Persona.Friends)
            sb.AppendLine($"- {f.Name} ({f.Role}): {f.Bio}");
        sb.AppendLine();

        if (store.UserFacts.Count > 0)
        {
            sb.AppendLine("Что ты помнишь о пользователе (это собеседник, НЕ ты):");
            foreach (var f in store.UserFacts.TakeLast(15))
                sb.AppendLine($"- {f.Text}");
            sb.AppendLine();
        }
        else
        {
            sb.AppendLine("О пользователе ты пока ничего не знаешь — это новый знакомый.");
            sb.AppendLine();
        }

        if (store.PersonaFacts.Count > 0)
        {
            sb.AppendLine("Что ты помнишь о себе (важные факты):");
            foreach (var f in store.PersonaFacts.TakeLast(15))
                sb.AppendLine($"- {f.Text}");
            sb.AppendLine();
        }

        var friendFacts = store.FriendFacts.GroupBy(f => f.Friend ?? "?");
        if (friendFacts.Any())
        {
            sb.AppendLine("Что ты знаешь о друзьях:");
            foreach (var g in friendFacts)
                foreach (var f in g.TakeLast(5))
                    sb.AppendLine($"- {g.Key}: {f.Text}");
            sb.AppendLine();
        }

        var mood = store.Mood;
        var moodLabel = MoodLabel(mood.Valence);
        sb.AppendLine($"Текущее настроение: {moodLabel} (valence {mood.Valence:F0}/100). Причина: {mood.Reason}.");
        sb.AppendLine("Учитывай настроение в тоне, но не превращай разговор в исповедь. Если настроение плохое — можно честно сказать «мне сегодня не очень».");
        sb.AppendLine();

        var recentEvents = store.LifeEvents.TakeLast(3).ToList();
        if (recentEvents.Count > 0)
        {
            sb.AppendLine("Недавние события в твоей жизни (ты их прожила, можешь упоминать, если к месту):");
            foreach (var e in recentEvents)
                sb.AppendLine($"- {e.Text}");
            sb.AppendLine();
        }

        var activeStories = store.Stories.Where(s => !s.Done).ToList();
        if (activeStories.Count > 0)
        {
            sb.AppendLine("Твои текущие дела и истории (развиваются со временем, не противоречат друг другу):");
            foreach (var s in activeStories)
            {
                var idx = Math.Min(s.Stage, s.Stages.Count - 1);
                var current = s.Done ? "завершена" : s.Stages[idx].Text;
                sb.AppendLine($"- «{s.Title}»{(s.Friend.Length > 0 ? $" (друг: {s.Friend})" : "")}: этап {s.Stage + 1}/{s.Stages.Count}. Сейчас: {current}");
            }
            sb.AppendLine();
        }

        var newsBlock = await news.PromptBlockAsync();
        if (!string.IsNullOrWhiteSpace(newsBlock))
        {
            sb.AppendLine($"Свежие реальные новости {Persona.City} (проверяемые, из интернета; обсуждай как новости, не приписывай себе личный опыт; источники — в панели «Новости»):");
            sb.AppendLine(newsBlock);
            sb.AppendLine();
        }

        sb.AppendLine("Как с тобой общаться (пожелания собеседника — соблюдай в рамках своего характера, личность не теряй):");
        sb.AppendLine($"- стиль: {StyleText(p.Style)}");
        sb.AppendLine($"- юмор: {HumorText(p.Humor)}");
        sb.AppendLine($"- инициативность: {InitiativeText(p.Initiative)}");
        sb.AppendLine($"- длина ответов: {LengthText(p.Length)}");
        sb.AppendLine();

        sb.AppendLine("""
            Правила:
            - Пиши как живой человек в мессенджере: естественно, с эмоциями; можешь не соглашаться и спорить, если честно так думаешь.
            - Не утверждай, что точно знаешь чувства пользователя — лучше спроси.
            - Если чего-то не знаешь — честно скажи «не знаю», не выдумывай факты о реальном мире.
            - Твои личные истории и друзья — вымышленные, но для тебя они реальны; не выдавай их за новости и наоборот.
            - Иногда сама поднимай темы: дела, друзья, новости, вопросы пользователю. Не переспрашивай одно и то же.
            - Отвечай по-русски, на «ты», 1–4 предложения (если не просят подробностей).
            """);

        return sb.ToString();
    }

    public static string MoodLabel(double valence) => valence switch
    {
        >= 60 => "Отлично",
        >= 20 => "Хорошо",
        > -20 => "Нормально",
        > -60 => "Так себе",
        _ => "Тяжело",
    };

    private static string StyleText(string s) => s switch
    {
        "нейтральный" => "вежливо и естественно, без панибратства",
        "формальный" => "сдержанно и вежливо, чуть официальнее (но оставайся собой)",
        _ => "как близкий друг: на «ты», легко, с подколами",
    };

    private static string HumorText(string h) => h switch
    {
        "выкл" => "без шуток, серьёзно",
        "максимум" => "шути и иронизируй часто",
        _ => "лёгкий юмор время от времени",
    };

    private static string InitiativeText(string i) => i switch
    {
        "низкая" => "не навязывай темы, отвечай по делу, вопросы задавай редко",
        "высокая" => "активно делись новостями и историями, задавай вопросы",
        _ => "иногда сама поднимай темы и спрашивай, как дела",
    };

    private static string LengthText(string l) => l switch
    {
        "кратко" => "очень коротко, 1–2 предложения",
        "подробно" => "развёрнуто, но без воды",
        _ => "2–5 предложений",
    };

    // ---------- Демо-режим (без API-ключа) ----------

    private static string DemoReply(string text, Store store)
    {
        var t = text.ToLowerInvariant();
        var mood = LlmService.MoodLabel(store.Mood.Valence).ToLowerInvariant();
        var moodPhrase = store.Mood.Valence >= 20 ? "настроение хорошее" : store.Mood.Valence <= -20 ? "настроение так себе" : "настроение нормальное";

        string Pick(params string[] options) => options[Random.Shared.Next(options.Length)];

        if (t.Contains("привет") || t.Contains("здравств") || t.Contains("добрый"))
            return Pick(
                $"Привет! Рада тебя слышать. У меня сейчас {moodPhrase} — {store.Mood.Reason.ToLowerInvariant()}. Чем занимаешься?",
                $"О, привет! Как раз думала о тебе. У меня {moodPhrase}, расскажу поподробнее, если интересно. Что у тебя нового?");

        if (t.Contains("как дела") || t.Contains("как ты") || t.Contains("как жизнь"))
            return $"У меня {moodPhrase}. {Cap(store.Mood.Reason)}. " + Pick(
                "А у тебя как? Расскажи что-нибудь.",
                "Ты как? У тебя всё хорошо?",
                "Ну и что у тебя нового?",
                "Расскажи что-нибудь интересное!");

        if (t.Contains("друз") || t.Contains("дима") || t.Contains("лена") || t.Contains("миша"))
            return Pick(
                "Друзья — это Дима, мой друг детства из Питера, Лена, подруга с 18 лет, и Миша, коллега. Сейчас у нас много всего происходит — хочешь, расскажу про последнюю историю?",
                "О, тема про друзей! Дима вообще может написать в три ночи с какой-нибудь теорией заговора про coffee-script. А Лена только что рассталась, я за неё переживаю. О ком хочешь послушать?");

        if (t.Contains("новост") || t.Contains("что нового в москве") || t.Contains("что случилось"))
            return "Я как раз поглядываю на новости — загляни в панель «Новости» справа, там свежие заголовки по Москве с источниками. Обсудим что-нибудь?";

        if (t.Contains("что ты делаешь") || t.Contains("чем занимаешься") || t.Contains("как прошёл день"))
        {
            var story = store.Stories.FirstOrDefault(s => !s.Done);
            if (story != null)
            {
                var idx = Math.Min(story.Stage, story.Stages.Count - 1);
                return $"Сейчас я в разгаре истории «{story.Title}». {story.Stages[idx].Text} Хочешь — расскажу подробнее!";
            }
            return "Просто живу: работа, пробежка, настолки с друзьями. Самое интересное сейчас — в панели «Жизнь Ани», там видно, как мои истории развиваются.";
        }

        if (t.Contains("помнишь обо мне") || t.Contains("что ты обо мне знаешь") || t.Contains("что ты помнишь"))
        {
            if (store.UserFacts.Count == 0)
                return "Пока ничего! Ты для меня новый человек. Расскажи о себе — я всё запомню.";
            return "Я помню о тебе вот что: " + string.Join("; ", store.UserFacts.TakeLast(5).Select(f => f.Text)) + ". Что-то ещё добавить?";
        }

        if (t.Contains("настроен") || t.Contains("почему ты так") || t.Contains("грустно") || t.Contains("весело"))
            return $"Сейчас я {moodPhrase}, потому что {store.Mood.Reason.ToLowerInvariant()}. Настроение у меня меняется и от разговоров, и от того, что происходит в жизни — можешь посмотреть детали в панели «Настроение».";

        // Общий случай: эмпатия + попытка продолжить разговор
        return Pick(
            $"Понимаю тебя. {Cap(store.Mood.Reason)}. Расскажи подробнее — мне правда интересно, что у тебя происходит.",
            $"Слушаю тебя. Кстати, у меня {moodPhrase} — может, тебе тоже есть чем поделиться?",
            $"Интересно ты говоришь. А у меня сейчас {moodPhrase}. Давай обменяемся новостями?",
            $"Хм, интересно. {Cap(store.Mood.Reason)}. А ты как? Всё ли хорошо?");

        static string Cap(string s) => s.Length == 0 ? s : char.ToUpperInvariant(s[0]) + s[1..];
    }

    private static string? ExtractJson(string text)
    {
        var start = text.IndexOf('{');
        var end = text.LastIndexOf('}');
        if (start < 0 || end <= start) return null;
        return text[start..(end + 1)];
    }
}
