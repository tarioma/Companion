using System.Xml.Linq;

namespace Companion;

public class NewsItem
{
    public string Title { get; set; } = "";
    public string Source { get; set; } = "";
    public string Link { get; set; } = "";
    public DateTimeOffset Published { get; set; }
}

/// <summary>
/// Реальные новости города персоны через Google News RSS (без API-ключа).
/// Кэширует результат; при сбое внешнего сервиса отдаёт последний успешный кэш
/// или ошибку — переписка при этом не страдает.
/// </summary>
public class NewsService
{
    private static readonly TimeSpan CacheTtl = TimeSpan.FromMinutes(30);

    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(12) };
    private List<NewsItem>? _cache;
    private DateTimeOffset _fetchedAt;
    private string? _lastError;

    public async Task<NewsResult> GetAsync(bool force = false)
    {
        if (!force && _cache != null && DateTimeOffset.Now - _fetchedAt < CacheTtl)
            return new NewsResult(_cache, _fetchedAt, null);

        try
        {
            var city = Uri.EscapeDataString(Persona.City);
            var url = $"https://news.google.com/rss/search?q={city}&hl=ru&gl=RU&ceid=RU:ru";
            var xml = await _http.GetStringAsync(url);
            var doc = XDocument.Parse(xml);

            var items = doc.Descendants()
                .Where(e => e.Name.LocalName == "item")
                .Take(15)
                .Select(ParseItem)
                .Where(i => !string.IsNullOrWhiteSpace(i.Link))
                .ToList();

            _cache = items;
            _fetchedAt = DateTimeOffset.Now;
            _lastError = null;
            return new NewsResult(items, _fetchedAt, null);
        }
        catch (Exception ex)
        {
            _lastError = ex.Message;
            return new NewsResult(_cache ?? [], _fetchedAt == default ? null : _fetchedAt, _lastError);
        }
    }

    /// <summary>Короткая выжимка для системного промпта. Никогда не бросает исключений.</summary>
    public async Task<string> PromptBlockAsync()
    {
        try
        {
            var result = await GetAsync();
            if (result.Items.Count == 0) return "";
            return string.Join("\n", result.Items.Take(5).Select(i => $"- {i.Title} ({i.Source})"));
        }
        catch
        {
            return "";
        }
    }

    private static NewsItem ParseItem(XElement item)
    {
        string? Child(string name) =>
            item.Elements().FirstOrDefault(e => e.Name.LocalName == name)?.Value;

        return new NewsItem
        {
            Title = (Child("title") ?? "").Trim(),
            Link = (Child("link") ?? "").Trim(),
            Source = (Child("source") ?? "Google News").Trim(),
            Published = DateTimeOffset.TryParse(Child("pubDate"), out var d) ? d : DateTimeOffset.Now,
        };
    }
}

public record NewsResult(List<NewsItem> Items, DateTimeOffset? FetchedAt, string? Error);
