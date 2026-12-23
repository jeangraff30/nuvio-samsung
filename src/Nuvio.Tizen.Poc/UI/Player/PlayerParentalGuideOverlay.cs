using Nuvio.Tizen.Core.Models;
using Nuvio.Tizen.Poc.Theme;
using Tizen.NUI;
using Tizen.NUI.BaseComponents;

namespace Nuvio.Tizen.Poc.UI.Player;

/// <summary>
/// Guia Parental estilo Nuvio TV (canto superior esquerdo ao iniciar o vídeo):
/// Selo colorido da Classificação Indicativa (L, 10, 12, 14, 16, 18 / A12) + barra vertical branca
/// + descritores empilhados (ex.: Linguagem Imprópria, Drogas, Conteúdo Sexual).
/// Auto-oculta após 7 segundos sem interferir nos controles do player.
/// </summary>
public sealed class PlayerParentalGuideOverlay : View
{
    private readonly View _badgeBox;
    private readonly TextLabel _badgeLabel;
    private readonly View _divider;
    private readonly View _descriptorsCol;
    private readonly global::Tizen.NUI.Timer _hideTimer;
    private bool _shownForCurrentPlayback;
    private IReadOnlyList<string>? _externalDescriptors;
    private MetaDetail? _lastShownMeta;

    public PlayerParentalGuideOverlay()
    {
        Position = new Position(72, 62);
        Size = new Size(560, 112);
        BackgroundColor = Color.Transparent;

        _badgeBox = new View
        {
            Position = new Position(0, 10),
            Size = new Size(76, 76),
            BackgroundColor = NuvioThemeTokens.FromHex("#F2C900"),
            CornerRadius = NuvioThemeTokens.UniformRadius(14f),
            CornerRadiusPolicy = VisualTransformPolicyType.Absolute,
            BorderlineWidth = 0f
        };
        NuvioUiComponents.ApplyDepthShadow(_badgeBox, blurRadius: 16f, opacity: 0.45f, offsetY: 6f, extents: 2f);

        _badgeLabel = new TextLabel
        {
            Position = new Position(0, 0),
            Size = new Size(76, 76),
            Text = "A12",
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 34f,
            TextColor = Color.White,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        NuvioUiComponents.ApplyFontWeight(_badgeLabel, "bold");
        _badgeBox.Add(_badgeLabel);
        Add(_badgeBox);

        _divider = new View
        {
            Position = new Position(94, 4),
            Size = new Size(3, 88),
            BackgroundColor = new Color(1f, 1f, 1f, 0.90f),
            CornerRadius = NuvioThemeTokens.UniformRadius(1.5f),
            CornerRadiusPolicy = VisualTransformPolicyType.Absolute
        };
        Add(_divider);

        _descriptorsCol = new View
        {
            Position = new Position(114, 4),
            Size = new Size(430, 96),
            BackgroundColor = Color.Transparent
        };
        Add(_descriptorsCol);

        _hideTimer = new global::Tizen.NUI.Timer(7000u);
        _hideTimer.Tick += (_, _) =>
        {
            _hideTimer.Stop();
            Hide();
            return false;
        };

        Hide();
    }

    public void ResetForNewPlayback()
    {
        _shownForCurrentPlayback = false;
        _externalDescriptors = null;
        _lastShownMeta = null;
        _hideTimer.Stop();
        Hide();
    }

    public void SetExternalDescriptors(IReadOnlyList<string>? descriptors)
    {
        _externalDescriptors = descriptors is { Count: > 0 } ? descriptors : null;
        if (_shownForCurrentPlayback && Visibility && _lastShownMeta is not null && _externalDescriptors is not null)
        {
            RenderDescriptors(_externalDescriptors);
        }
    }

    public void ShowOnceForMeta(MetaDetail? meta)
    {
        if (_shownForCurrentPlayback || meta is null) return;
        _shownForCurrentPlayback = true;
        _lastShownMeta = meta;

        var (badgeText, badgeHex, needsBorder, fallbackDescriptors) = ResolveParentalInfo(meta);
        var descriptors = _externalDescriptors is { Count: > 0 } ? _externalDescriptors : fallbackDescriptors;
        if (string.IsNullOrEmpty(badgeText) && (_externalDescriptors is null || _externalDescriptors.Count == 0))
        {
            Hide();
            return;
        }
        if (string.IsNullOrEmpty(badgeText))
        {
            badgeText = "PG";
            badgeHex = "#F2C900";
        }

        _badgeLabel.Text = badgeText;
        _badgeLabel.PixelSize = badgeText.Length >= 3 ? 30f : 36f;
        _badgeBox.BackgroundColor = NuvioThemeTokens.FromHex(badgeHex);
        _badgeBox.BorderlineWidth = needsBorder ? 2f : 0f;
        _badgeBox.BorderlineColor = needsBorder ? new Color(1f, 1f, 1f, 0.72f) : Color.Transparent;

        RenderDescriptors(descriptors);

        Show();
        RaiseToTop();
        _hideTimer.Stop();
        _hideTimer.Start();
    }

    private void RenderDescriptors(IReadOnlyList<string> descriptors)
    {
        while (_descriptorsCol.ChildCount > 0)
        {
            var child = _descriptorsCol.GetChildAt(0);
            _descriptorsCol.Remove(child);
            child.Dispose();
        }

        float rowH = 29f;
        int count = Math.Min(3, descriptors.Count);
        float totalH = Math.Max(76f, count * rowH);
        float startY = Math.Max(0f, (88f - (count * rowH)) / 2f);
        _divider.SizeHeight = Math.Max(76f, count * rowH + 8f);

        for (int i = 0; i < count; i++)
        {
            var lbl = new TextLabel
            {
                Position = new Position(0, startY + i * rowH),
                Size = new Size(430, rowH),
                Text = descriptors[i],
                FontFamily = NuvioThemeTokens.PrimaryFontFamily,
                PixelSize = 22f,
                TextColor = new Color(1f, 1f, 1f, 0.96f),
                VerticalAlignment = VerticalAlignment.Center,
                Ellipsis = true,
                TextShadow = new TextShadow(new Color(0f, 0f, 0f, 0.75f), new Vector2(0f, 2f), 5f)
            };
            NuvioUiComponents.ApplyFontWeight(lbl, "semibold");
            _descriptorsCol.Add(lbl);
        }

        SizeHeight = totalH + 24f;
    }

    public void DismissImmediately()
    {
        _hideTimer.Stop();
        Hide();
    }

    private static (string Badge, string ColorHex, bool Border, List<string> Descriptors) ResolveParentalInfo(MetaDetail meta)
    {
        var raw = (meta.Certification ?? string.Empty).Trim().ToUpperInvariant();
        var genres = meta.Genres ?? new List<string>();
        var genresLower = string.Join(" ", genres).ToLowerInvariant();

        string badge;
        string colorHex;
        bool border = false;
        int ageLevel;

        if (raw is "L" or "AL" or "G" or "TV-G" or "TV-Y" or "TV-Y7" or "LIVRE")
        {
            badge = "L"; colorHex = "#009C3B"; ageLevel = 0;
        }
        else if (raw is "10" or "A10" or "PG" or "TV-PG")
        {
            badge = "A10"; colorHex = "#0095D9"; ageLevel = 10;
        }
        else if (raw is "12" or "A12" or "PG-13")
        {
            badge = "A12"; colorHex = "#F2C900"; ageLevel = 12;
        }
        else if (raw is "14" or "A14" or "TV-14")
        {
            badge = "A14"; colorHex = "#F58220"; ageLevel = 14;
        }
        else if (raw is "16" or "A16" or "R")
        {
            badge = "A16"; colorHex = "#E31E24"; ageLevel = 16;
        }
        else if (raw is "18" or "A18" or "TV-MA" or "NC-17" or "X")
        {
            badge = "A18"; colorHex = "#141414"; border = true; ageLevel = 18;
        }
        else if (!string.IsNullOrWhiteSpace(raw) && raw.Length <= 5)
        {
            badge = raw; colorHex = "#F2C900"; ageLevel = 12;
        }
        else
        {
            // Sem certificação explícita: não exibe selo inventado
            return (string.Empty, "#F2C900", false, new List<string>());
        }

        var descriptors = new List<string>();
        if (ageLevel == 0)
        {
            descriptors.Add("Livre para todos os públicos");
        }
        else
        {
            if (genresLower.Contains("action") || genresLower.Contains("ação") ||
                genresLower.Contains("crime") || genresLower.Contains("war") ||
                genresLower.Contains("guerra") || genresLower.Contains("thriller"))
            {
                descriptors.Add("Violência");
            }
            if (genresLower.Contains("horror") || genresLower.Contains("terror") ||
                genresLower.Contains("mystery") || genresLower.Contains("mistério") ||
                genresLower.Contains("suspense"))
            {
                descriptors.Add("Medo e Tensão");
            }
            if (ageLevel >= 12)
            {
                descriptors.Add("Linguagem Imprópria");
            }
            if (ageLevel >= 14 && (genresLower.Contains("drama") || genresLower.Contains("crime") || genresLower.Contains("sci-fi") || genresLower.Contains("ficção")))
            {
                descriptors.Add("Drogas Lícitas");
            }
            if (ageLevel >= 16)
            {
                descriptors.Add("Conteúdo Sexual");
            }
            if (descriptors.Count == 0)
            {
                descriptors.Add(ageLevel >= 14 ? "Temas Sensíveis" : "Classificação Indicativa");
            }
        }

        return (badge, colorHex, border, descriptors.Distinct().Take(3).ToList());
    }
}
