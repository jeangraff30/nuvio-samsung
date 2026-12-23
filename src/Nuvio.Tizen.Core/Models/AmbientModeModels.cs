namespace Nuvio.Tizen.Core.Models;

public static class AmbientModeConstants
{
    public const int DefaultTimeoutMinutes = 5;
    public const int MaxCatalogs = 3;
    public static readonly int[] TimeoutOptionsMinutes = { 1, 2, 5, 10, 15, 30 };
}

public sealed record AmbientSlide
{
    public string Id { get; init; } = string.Empty;
    public string Type { get; init; } = "movie";
    public string Title { get; init; } = string.Empty;
    public string BackdropUrl { get; init; } = string.Empty;
    public string? LogoUrl { get; init; }
    public string? ImdbRating { get; init; }

    public string BuildTopMetaLine(string movieLabel, string seriesLabel)
    {
        var typeText = Type.Equals("series", StringComparison.OrdinalIgnoreCase) ? seriesLabel : movieLabel;
        return string.IsNullOrWhiteSpace(ImdbRating)
            ? typeText
            : $"{typeText}  ·  ★ {ImdbRating.Trim()}";
    }
}

public readonly record struct AmbientMotionPreset(
    float StartScale,
    float EndScale,
    float StartXFrac = 0f,
    float EndXFrac = 0f,
    float StartYFrac = 0f,
    float EndYFrac = 0f);

public static class AmbientSlideBuilder
{
    // Mesmas 7 trajetórias suaves de Ken Burns do Nuvio Android (AmbientMotion.kt)
    public static readonly AmbientMotionPreset[] MotionPresets =
    {
        new(1.00f, 1.06f),
        new(1.07f, 1.01f),
        new(1.06f, 1.06f, StartXFrac: -0.025f, EndXFrac: 0.025f),
        new(1.06f, 1.06f, StartXFrac: 0.025f, EndXFrac: -0.025f),
        new(1.06f, 1.06f, StartYFrac: 0.020f, EndYFrac: -0.020f),
        new(1.02f, 1.08f, EndXFrac: -0.025f, EndYFrac: -0.020f),
        new(1.02f, 1.08f, EndXFrac: 0.025f, EndYFrac: 0.020f)
    };

    public static AmbientMotionPreset NextMotion(AmbientMotionPreset? previous, Random? rng = null)
    {
        var random = rng ?? Random.Shared;
        if (previous is null)
        {
            return MotionPresets[random.Next(MotionPresets.Length)];
        }

        var candidates = MotionPresets.Where(m => m != previous.Value).ToArray();
        return candidates[random.Next(candidates.Length)];
    }

    public static List<AmbientSlide> BuildSlides(
        IReadOnlyList<CatalogRowData> catalogRows,
        IReadOnlyList<string>? selectedCatalogKeys,
        IReadOnlyList<CatalogItem>? heroSpotlights = null,
        IReadOnlyDictionary<string, CatalogItem>? enrichedById = null,
        int maxSlides = 30)
    {
        var result = new List<AmbientSlide>();
        if (maxSlides <= 0) return result;

        var selectedSet = selectedCatalogKeys is { Count: > 0 }
            ? new HashSet<string>(selectedCatalogKeys.Where(k => !string.IsNullOrWhiteSpace(k)), StringComparer.OrdinalIgnoreCase)
            : null;

        var sourceRows = selectedSet is not null
            ? catalogRows.Where(r => selectedSet.Contains(r.Key) && r.Items.Count > 0).ToList()
            : catalogRows.Where(r => r.Items.Count > 0).ToList();

        // Se nenhum catálogo selecionado existir mais nos carregados, cai no padrão (todos)
        if (sourceRows.Count == 0 && catalogRows.Count > 0)
        {
            sourceRows = catalogRows.Where(r => r.Items.Count > 0).ToList();
        }

        var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void TryAdd(CatalogItem raw)
        {
            if (result.Count >= maxSlides) return;
            if (string.IsNullOrWhiteSpace(raw.Id)) return;

            var item = enrichedById is not null && enrichedById.TryGetValue(raw.Id, out var enriched)
                ? enriched
                : raw;

            if (!item.IsReleased) return;
            var bg = !string.IsNullOrWhiteSpace(item.Background)
                ? item.Background!.Trim()
                : (!string.IsNullOrWhiteSpace(item.LandscapePoster) ? item.LandscapePoster!.Trim() : null);
            if (string.IsNullOrWhiteSpace(bg)) return;
            if (!seenIds.Add(item.Id)) return;

            result.Add(new AmbientSlide
            {
                Id = item.Id,
                Type = item.Type,
                Title = item.Name,
                BackdropUrl = bg,
                LogoUrl = string.IsNullOrWhiteSpace(item.Logo) ? null : item.Logo!.Trim(),
                ImdbRating = string.IsNullOrWhiteSpace(item.ImdbRating) ? null : item.ImdbRating!.Trim()
            });
        }

        // Se usuário não restringiu catálogos, inclui primeiro os destaques do Hero (já possuem arte 16:9 + logo + nota)
        if (selectedSet is null && heroSpotlights is { Count: > 0 })
        {
            foreach (var hero in heroSpotlights)
            {
                TryAdd(hero);
            }
        }

        // Intercala em round-robin entre os catálogos para variar filmes e séries
        int maxDepth = sourceRows.Count > 0 ? sourceRows.Max(r => r.Items.Count) : 0;
        for (int idx = 0; idx < maxDepth && result.Count < maxSlides; idx++)
        {
            foreach (var row in sourceRows)
            {
                if (result.Count >= maxSlides) break;
                if (idx < row.Items.Count)
                {
                    TryAdd(row.Items[idx]);
                }
            }
        }

        return result;
    }
}

/// <summary>
/// Controlador de inatividade do Modo Ambiente em paridade com AmbientIdleController.kt do Nuvio Android:
/// rastreia a última interação do controle e consome Down + Up da tecla que acorda a tela
/// para nunca acionar um botão/ação acidentalmente ao sair do Modo Ambiente.
/// </summary>
public sealed class AmbientIdleGuard
{
    private long _lastInteractionMs;
    private int? _swallowedKeyCode;

    public bool IsShowing { get; private set; }
    public long LastInteractionMs => _lastInteractionMs;

    public AmbientIdleGuard(long initialNowMs)
    {
        _lastInteractionMs = initialNowMs;
    }

    public void OnInteraction(long nowMs)
    {
        _lastInteractionMs = nowMs;
    }

    public bool ShouldTrigger(long nowMs, bool enabled, int timeoutMinutes, bool allowed)
    {
        if (!enabled || !allowed || IsShowing) return false;
        int clampedMin = Math.Clamp(timeoutMinutes, 1, 120);
        long timeoutMs = clampedMin * 60_000L;
        return (nowMs - _lastInteractionMs) >= timeoutMs;
    }

    public void Show()
    {
        IsShowing = true;
    }

    public void Dismiss(long nowMs)
    {
        IsShowing = false;
        _lastInteractionMs = nowMs;
    }

    /// <summary>
    /// Retorna true se a tecla deve ser consumida (engolida) porque acordou o Modo Ambiente.
    /// </summary>
    public bool ConsumeKeyEvent(int keyCode, bool isDown, bool isUp, long nowMs, out bool dismissedNow)
    {
        dismissedNow = false;
        _lastInteractionMs = nowMs;

        if (_swallowedKeyCode.HasValue && _swallowedKeyCode.Value == keyCode)
        {
            if (isUp)
            {
                _swallowedKeyCode = null;
            }
            return true;
        }

        _swallowedKeyCode = null;
        if (IsShowing && isDown)
        {
            _swallowedKeyCode = keyCode;
            IsShowing = false;
            dismissedNow = true;
            return true;
        }

        return false;
    }
}
