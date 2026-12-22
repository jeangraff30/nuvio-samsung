using Nuvio.Tizen.Core.Addons;
using Nuvio.Tizen.Core.Localization;
using Nuvio.Tizen.Core.Models;
using Nuvio.Tizen.Core.Streams;
using Nuvio.Tizen.Poc.Theme;
using Tizen.NUI;
using Tizen.NUI.BaseComponents;

namespace Nuvio.Tizen.Poc.UI;

/// <summary>
/// Nuvio TV (tvOS 18 Liquid Glass) Centered Stream Source Selection Popup:
/// - Floats over the full-bleed Detail or Home screen with frosted GPU BackgroundBlur
/// - Filter pills (Todas, PT / Dub, Em Cache, 4K UHD, 1080p, Seguras TV, + per-addon pills)
/// - Crisp Nuvio TV source rows turning pure WHITE with BLACK text on focus, showing
///   resolution, language/dub badge, HDR/codec, audio, file size, availability/offline badge, and "★ MELHOR" pick
/// - Live inline resolving banner & smooth scale-fade transitions
/// </summary>
public sealed class NuvioStreamPopupOverlay : View
{
    private readonly View _scrim;
    private readonly View _sheet;
    private readonly TextLabel _titleLabel;
    private readonly TextLabel _summaryLabel;
    private readonly NuvioFocusableCard _closeBtn;
    private readonly NuvioScrollRow _filterRow;
    private readonly NuvioVerticalList _list;
    private readonly TextLabel _emptyOrLoadingLabel;
    private readonly TextLabel _statusFooterLabel;

    private IReadOnlyList<AddonStreamItem> _allStreams = Array.Empty<AddonStreamItem>();
    private IReadOnlyList<StremioAddonClient.AddonStreamFetchStatus> _addonStatuses = Array.Empty<StremioAddonClient.AddonStreamFetchStatus>();
    private IReadOnlySet<string> _failedStreamKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    private int? _targetSeason;
    private int? _targetEpisode;
    private string _activeFilter = "all";
    private int _subtitlesCount;
    private View? _firstStreamFocusView;

    public static string BuildStreamFailureKey(AddonStreamItem stream)
    {
        if (!string.IsNullOrWhiteSpace(stream.Url)) return stream.Url!.Trim();
        if (!string.IsNullOrWhiteSpace(stream.ClientResolveInfoHash)) return $"hash:{stream.ClientResolveInfoHash!.Trim()}";
        if (!string.IsNullOrWhiteSpace(stream.InfoHash)) return $"hash:{stream.InfoHash!.Trim()}";
        return $"{stream.AddonName}|{stream.Name}|{stream.DisplayTitle}";
    }

    public bool IsOpen => Visibility;

    public event Action<AddonStreamItem>? StreamActivated;
    public event Action? Closed;

    public NuvioStreamPopupOverlay()
    {
        Size = new Size(NuvioThemeTokens.ViewportWidth, NuvioThemeTokens.ViewportHeight);
        Position = new Position(0, 0);
        BackgroundColor = Color.Transparent;

        _scrim = new View
        {
            Size = new Size(NuvioThemeTokens.ViewportWidth, NuvioThemeTokens.ViewportHeight),
            Position = new Position(0, 0),
            BackgroundColor = new Color(0f, 0f, 0f, 0.56f)
        };
        Add(_scrim);

        // Centered Nuvio TV Liquid Glass Sheet (#1C1C1E Charcoal + depth shadow + #3A3A3C border)
        _sheet = new View
        {
            Position = new Position(340, 116),
            Size = new Size(1240, 848),
            BackgroundColor = NuvioThemeTokens.FromHex("#1C1C1E", 0.88f),
            CornerRadius = NuvioThemeTokens.UniformRadius(36f),
            CornerRadiusPolicy = VisualTransformPolicyType.Absolute,
            BorderlineWidth = 1f,
            BorderlineColor = NuvioThemeTokens.Border
        };
        UiAnimationHelper.TryApplyBackgroundBlur(_sheet, 36f);
        NuvioUiComponents.ApplyDepthShadow(_sheet, blurRadius: 42f, opacity: 0.72f, offsetY: 20f, extents: 8f);
        Add(_sheet);

        // Header
        _sheet.Add(new TextLabel
        {
            Position = new Position(44, 30),
            Size = new Size(420, 26),
            Text = L.T("stream_popup.header"),
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 16f,
            TextColor = new Color(1f, 1f, 1f, 0.56f)
        });

        _titleLabel = new TextLabel
        {
            Position = new Position(44, 56),
            Size = new Size(1060, 46),
            Text = L.T("stream_popup.loading_sources"),
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 34f,
            TextColor = Color.White,
            Ellipsis = true
        };
        _sheet.Add(_titleLabel);

        _summaryLabel = new TextLabel
        {
            Position = new Position(44, 106),
            Size = new Size(1060, 28),
            Text = L.T("stream_popup.querying_addons"),
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 19f,
            TextColor = new Color(1f, 1f, 1f, 0.72f),
            Ellipsis = true
        };
        _sheet.Add(_summaryLabel);

        // Top-right circular Close button
        _closeBtn = new NuvioFocusableCard(
            width: 52f,
            height: 52f,
            normalBackground: new Color(1f, 1f, 1f, 0.12f),
            focusedBackground: Color.White,
            focusRingColor: Color.White,
            cornerRadius: 26f,
            focusedScale: 1.08f)
        {
            Position = new Position(1148, 36),
            BorderlineWidth = 1f,
            BorderlineColor = new Color(1f, 1f, 1f, 0.22f)
        };
        var closeLbl = new TextLabel
        {
            Size = new Size(52, 52),
            Text = "✕",
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 22f,
            TextColor = Color.White,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        _closeBtn.Add(closeLbl);
        _closeBtn.FocusGained += (_, _) => closeLbl.TextColor = Color.Black;
        _closeBtn.FocusLost += (_, _) => closeLbl.TextColor = Color.White;
        _closeBtn.Activated += (_, _) => Close(notifyCaller: true);
        _sheet.Add(_closeBtn);

        // Horizontal Nuvio TV Filter Pills Row
        _filterRow = new NuvioScrollRow(1152f, 60f, itemWidth: 168f, gap: 12f, paddingLeft: 0f)
        {
            Position = new Position(44, 148)
        };
        _sheet.Add(_filterRow);

        // Subtle separator line
        _sheet.Add(new View
        {
            Position = new Position(44, 218),
            Size = new Size(1152, 1),
            BackgroundColor = new Color(1f, 1f, 1f, 0.12f)
        });

        // Scrollable Source Cards List
        _list = new NuvioVerticalList(1152f, 550f, gap: 12f)
        {
            Position = new Position(44, 232)
        };
        _sheet.Add(_list);

        _emptyOrLoadingLabel = new TextLabel
        {
            Position = new Position(64, 420),
            Size = new Size(1112, 84),
            Text = "Buscando fontes nos addons...",
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 26f,
            TextColor = new Color(1f, 1f, 1f, 0.78f),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            MultiLine = true
        };
        _sheet.Add(_emptyOrLoadingLabel);

        // Bottom Status & Control Hint Bar
        _statusFooterLabel = new TextLabel
        {
            Position = new Position(44, 796),
            Size = new Size(1152, 34),
            Text = "OK Reproduzir  ·  ▲ ▼ Selecionar  ·  ◀ ▶ Filtrar  ·  Voltar Fechar",
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 18f,
            TextColor = new Color(1f, 1f, 1f, 0.56f),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Ellipsis = true
        };
        _sheet.Add(_statusFooterLabel);

        Hide();
    }

    public void OpenLoading(string title)
    {
        _allStreams = Array.Empty<AddonStreamItem>();
        _addonStatuses = Array.Empty<StremioAddonClient.AddonStreamFetchStatus>();
        _targetSeason = null;
        _targetEpisode = null;
        _activeFilter = "all";
        _subtitlesCount = 0;
        _firstStreamFocusView = null;

        _titleLabel.Text = title;
        _summaryLabel.Text = "Consultando addons e resolvedores Debrid...";
        _statusFooterLabel.Text = "Aguarde — buscando as melhores fontes para sua Samsung TV...";
        _filterRow.ClearItems();
        _list.ClearEntries();
        _emptyOrLoadingLabel.Text = "Buscando fontes nos addons...";
        _emptyOrLoadingLabel.Show();

        if (!Visibility)
        {
            Show();
            UiAnimationHelper.FadeIn(_scrim, 180);
            UiAnimationHelper.ScaleFadeIn(_sheet, 220);
        }
        // Trap focus strictly on _closeBtn while loading so D-pad never leaks behind the popup
        _closeBtn.UpFocusableView = _closeBtn;
        _closeBtn.DownFocusableView = _closeBtn;
        _closeBtn.LeftFocusableView = _closeBtn;
        _closeBtn.RightFocusableView = _closeBtn;
        FocusManager.Instance.SetCurrentFocusView(_closeBtn);
    }

    public void SetSubtitlesSummary(int count)
    {
        _subtitlesCount = count;
        RefreshSummaryLine();
    }

    public void SetAddonStatuses(IReadOnlyList<StremioAddonClient.AddonStreamFetchStatus> statuses)
    {
        _addonStatuses = statuses;
        RefreshSummaryLine();
    }

    public void SetFailedStreamKeys(IReadOnlySet<string> failedKeys)
    {
        _failedStreamKeys = failedKeys;
    }

    public void SetResolvingStatus(string status)
    {
        _statusFooterLabel.Text = status;
        _statusFooterLabel.TextColor = NuvioThemeTokens.AccentOcean;
    }

    public void BindStreams(IReadOnlyList<AddonStreamItem> streams, int? targetSeason = null, int? targetEpisode = null)
    {
        _allStreams = streams;
        _targetSeason = targetSeason;
        _targetEpisode = targetEpisode;
        _activeFilter = "all";
        _statusFooterLabel.TextColor = new Color(1f, 1f, 1f, 0.58f);
        _statusFooterLabel.Text = "OK Reproduzir  ·  ▲ ▼ Selecionar  ·  ◀ ▶ Filtrar  ·  Voltar Fechar";

        RebuildFilterPills();
        RebuildStreamCards(focusFirst: true);
        RefreshSummaryLine();
    }

    public void Close(bool notifyCaller = true)
    {
        if (!Visibility) return;
        UiAnimationHelper.FadeOutAndHide(_scrim, 150);
        UiAnimationHelper.FadeOutAndHide(_sheet, 160, () =>
        {
            Hide();
            _scrim.Opacity = 1f;
            _scrim.Show();
            _sheet.Opacity = 1f;
            _sheet.Scale = new Vector3(1f, 1f, 1f);
            _sheet.Show();
            if (notifyCaller) Closed?.Invoke();
        });
    }

    private bool IsStreamMarkedFailed(AddonStreamItem stream) =>
        _failedStreamKeys.Contains(BuildStreamFailureKey(stream)) ||
        (!string.IsNullOrWhiteSpace(stream.Url) && _failedStreamKeys.Contains(stream.Url!.Trim()));

    private void RefreshSummaryLine()
    {
        var offlineAddons = _addonStatuses.Where(a => !a.IsOnline).ToList();
        string offlinePart = offlineAddons.Count > 0
            ? $"  ·  ✕ Offline: {string.Join(", ", offlineAddons.Take(3).Select(a => $"{Truncate(a.AddonName, 14)} ({a.ErrorReason ?? "Offline"})"))}"
            : string.Empty;

        if (_allStreams.Count == 0)
        {
            if (offlineAddons.Count > 0)
            {
                _summaryLabel.Text = $"Nenhum stream retornado{offlinePart}";
            }
            return;
        }

        int safeCount = _allStreams.Count(s => s.Compatibility.IsSafe);
        int ptCount = _allStreams.Count(s => StreamEpisodeMatcher.EvaluateDisplayBadges(s, IsStreamMarkedFailed(s)).IsPortugueseOrDub);
        int cachedCount = _allStreams.Count(s => StreamEpisodeMatcher.EvaluateDisplayBadges(s, IsStreamMarkedFailed(s)).IsCachedOrInstant);

        var parts = new List<string>
        {
            $"⚡ {_allStreams.Count} fontes ({cachedCount} prontas · {safeCount} TV OK)"
        };
        if (ptCount > 0) parts.Add($"🇧🇷 {ptCount} PT/Dub");
        if (_targetEpisode is > 0)
        {
            int exactCount = _allStreams.Count(s => StreamEpisodeMatcher.EvaluateStream(s, _targetSeason, _targetEpisode).Kind == EpisodeMatchKind.Match);
            if (exactCount > 0) parts.Add($"✓ {exactCount} E{_targetEpisode.Value:00}");
        }
        if (_subtitlesCount > 0) parts.Add($"{_subtitlesCount} leg.");

        _summaryLabel.Text = string.Join("  ·  ", parts) + offlinePart;
    }

    private void RebuildFilterPills()
    {
        _filterRow.ClearItems();
        if (_allStreams.Count == 0) return;

        var filters = new List<(string Key, string Label)>
        {
            ("all", $"Todas ({_allStreams.Count})")
        };

        int countPt = _allStreams.Count(s => StreamEpisodeMatcher.EvaluateDisplayBadges(s, IsStreamMarkedFailed(s)).IsPortugueseOrDub);
        if (countPt > 0 && countPt < _allStreams.Count)
        {
            filters.Add(("pt_dub", $"🇧🇷 PT / Dub ({countPt})"));
        }

        int countCached = _allStreams.Count(s => StreamEpisodeMatcher.EvaluateDisplayBadges(s, IsStreamMarkedFailed(s)).IsCachedOrInstant);
        if (countCached > 0 && countCached < _allStreams.Count)
        {
            filters.Add(("cached", $"⚡ Em Cache ({countCached})"));
        }

        if (_targetEpisode is > 0)
        {
            int countEpMatch = _allStreams.Count(s => StreamEpisodeMatcher.EvaluateStream(s, _targetSeason, _targetEpisode).Kind == EpisodeMatchKind.Match);
            if (countEpMatch > 0 && countEpMatch < _allStreams.Count)
            {
                filters.Add(("ep_exact", $"✓ Só E{_targetEpisode.Value:00} ({countEpMatch})"));
            }
        }

        int count4k = _allStreams.Count(Is4kStream);
        if (count4k > 0) filters.Add(("4k", $"4K UHD ({count4k})"));

        int count1080 = _allStreams.Count(Is1080Stream);
        if (count1080 > 0) filters.Add(("1080p", $"1080p ({count1080})"));

        int countSafe = _allStreams.Count(s => s.Compatibility.IsSafe);
        if (countSafe > 0 && countSafe < _allStreams.Count) filters.Add(("safe", $"✓ TV OK ({countSafe})"));

        foreach (var addonName in _allStreams.Select(s => s.AddonName).Where(a => !string.IsNullOrWhiteSpace(a)).Distinct(StringComparer.OrdinalIgnoreCase).Take(4))
        {
            filters.Add(($"addon:{addonName}", Truncate(addonName, 14)));
        }

        var filterPills = new List<NuvioFocusableCard>();
        foreach (var (key, label) in filters)
        {
            string fKey = key;
            bool selected = string.Equals(_activeFilter, fKey, StringComparison.OrdinalIgnoreCase);
            var pill = new NuvioFocusableCard(
                width: 168f,
                height: 44f,
                normalBackground: selected ? new Color(1f, 1f, 1f, 0.24f) : new Color(1f, 1f, 1f, 0.08f),
                focusedBackground: Color.White,
                focusRingColor: Color.White,
                cornerRadius: 22f,
                focusedScale: 1.04f)
            {
                BorderlineWidth = selected ? 1f : 0f,
                BorderlineColor = new Color(1f, 1f, 1f, 0.30f)
            };
            var lbl = new TextLabel
            {
                Size = new Size(168, 44),
                Text = label,
                FontFamily = NuvioThemeTokens.PrimaryFontFamily,
                PixelSize = 18f,
                TextColor = selected ? Color.White : new Color(1f, 1f, 1f, 0.78f),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Ellipsis = true
            };
            pill.Add(lbl);
            pill.FocusGained += (_, _) => lbl.TextColor = Color.Black;
            pill.FocusLost += (_, _) => lbl.TextColor = string.Equals(_activeFilter, fKey, StringComparison.OrdinalIgnoreCase)
                ? Color.White
                : new Color(1f, 1f, 1f, 0.78f);
            pill.Activated += (_, _) =>
            {
                if (string.Equals(_activeFilter, fKey, StringComparison.OrdinalIgnoreCase)) return;
                _activeFilter = fKey;
                RebuildFilterPills();
                RebuildStreamCards(focusFirst: true);
            };
            filterPills.Add(pill);
            _filterRow.AddItem(pill);
        }

        _closeBtn.UpFocusableView = _closeBtn;
        _closeBtn.LeftFocusableView = _closeBtn;
        _closeBtn.RightFocusableView = _closeBtn;
        _closeBtn.DownFocusableView = _filterRow.FirstItem ?? _firstStreamFocusView ?? _closeBtn;
        _filterRow.BindVerticalNeighbors(_closeBtn, _firstStreamFocusView);
        if (filterPills.Count > 0)
        {
            filterPills[0].LeftFocusableView = filterPills[0];
            filterPills[^1].RightFocusableView = filterPills[^1];
            if (_firstStreamFocusView is null)
            {
                foreach (var p in filterPills) p.DownFocusableView = p;
            }
        }
    }

    private void RebuildStreamCards(bool focusFirst)
    {
        _list.ClearEntries();
        _firstStreamFocusView = null;

        var filtered = FilterStreams(_allStreams, _activeFilter);
        if (filtered.Count == 0)
        {
            _emptyOrLoadingLabel.Text = _allStreams.Count == 0
                ? "Nenhuma fonte encontrada nos addons para este título.\nAdicione/verifique seus addons ou chaves Debrid em Conta."
                : "Nenhuma fonte corresponde a este filtro.";
            _emptyOrLoadingLabel.Show();
            _closeBtn.DownFocusableView = _filterRow.FirstItem ?? _closeBtn;
            _filterRow.BindVerticalNeighbors(_closeBtn, null);
            foreach (var p in _filterRow.Items) p.DownFocusableView = p;
            if (focusFirst)
            {
                FocusManager.Instance.SetCurrentFocusView(_filterRow.FirstItem ?? _closeBtn);
            }
            return;
        }

        _emptyOrLoadingLabel.Hide();

        var cards = new List<NuvioFocusableCard>();
        for (int i = 0; i < filtered.Count; i++)
        {
            var stream = filtered[i];
            var epEval = StreamEpisodeMatcher.EvaluateStream(stream, _targetSeason, _targetEpisode);
            bool isBestPick = i == 0 && stream.Compatibility.IsSafe && epEval.Kind != EpisodeMatchKind.Mismatch;
            var card = CreateNuvioStreamRow(stream, isBestPick, epEval);
            cards.Add(card);
            _list.AddEntry(card, 102f, card);
        }

        // Strict 4-way focus trap inside the popup so Left/Right/Down NEVER escape to Home behind the scrim
        for (int i = 0; i < cards.Count; i++)
        {
            cards[i].UpFocusableView = i > 0 ? cards[i - 1] : (_filterRow.FirstItem ?? _closeBtn);
            cards[i].DownFocusableView = i + 1 < cards.Count ? cards[i + 1] : cards[i];
            cards[i].LeftFocusableView = cards[i];
            cards[i].RightFocusableView = cards[i];
        }

        _firstStreamFocusView = cards[0];
        _filterRow.BindVerticalNeighbors(_closeBtn, _firstStreamFocusView);
        _closeBtn.UpFocusableView = _closeBtn;
        _closeBtn.LeftFocusableView = _closeBtn;
        _closeBtn.RightFocusableView = _closeBtn;
        _closeBtn.DownFocusableView = _filterRow.FirstItem ?? _firstStreamFocusView;

        if (focusFirst)
        {
            FocusManager.Instance.SetCurrentFocusView(_firstStreamFocusView);
        }
    }

    private NuvioFocusableCard CreateNuvioStreamRow(AddonStreamItem stream, bool isBestPick, StreamEpisodeEvaluation epEval)
    {
        bool isFailed = IsStreamMarkedFailed(stream);
        var badges = StreamEpisodeMatcher.EvaluateDisplayBadges(stream, isFailed);
        bool isMismatch = epEval.Kind == EpisodeMatchKind.Mismatch;
        bool isAlertRow = isMismatch || isFailed;

        var card = new NuvioFocusableCard(
            width: 1152f,
            height: 102f,
            normalBackground: isAlertRow ? NuvioThemeTokens.FromHex("#2C1A1A", 0.92f) : NuvioThemeTokens.Surface,
            focusedBackground: NuvioThemeTokens.Accent,
            focusRingColor: Color.Transparent,
            cornerRadius: NuvioUiComponents.CardCornerRadius,
            focusedScale: 1.015f,
            borderless: true,
            enableDepthShadow: true);

        // Left Resolution Pill (Nuvio TV Info Blue for 4K, Secondary Charcoal for HD)
        var resTag = DetectResolutionTag(stream);
        var resBadge = new View
        {
            Position = new Position(18, 22),
            Size = new Size(92, 58),
            BackgroundColor = resTag == "4K"
                ? NuvioThemeTokens.Info
                : NuvioThemeTokens.Secondary,
            CornerRadius = NuvioThemeTokens.UniformRadius(14f),
            CornerRadiusPolicy = VisualTransformPolicyType.Absolute
        };
        var resLbl = new TextLabel
        {
            Size = new Size(92, 58),
            Text = resTag,
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 22f,
            TextColor = resTag == "4K" ? NuvioThemeTokens.Primary : NuvioThemeTokens.TextPrimary,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        NuvioUiComponents.ApplyFontWeight(resLbl, "bold");
        resBadge.Add(resLbl);
        card.Add(resBadge);

        float nextX = 122f;

        // Optional Episode Match / Mismatch Pill right next to Resolution
        if (!string.IsNullOrWhiteSpace(epEval.BadgeText))
        {
            var epColorHex = epEval.Kind switch
            {
                EpisodeMatchKind.Match => "#30D158",
                EpisodeMatchKind.Mismatch => "#FF453A",
                _ => "#FFD60A"
            };
            var epBg = NuvioThemeTokens.FromHex(epColorHex, epEval.Kind == EpisodeMatchKind.Mismatch ? 0.28f : 0.18f);
            var epFg = NuvioThemeTokens.FromHex(epColorHex);
            float badgeW = epEval.BadgeText.Length >= 8 ? 116f : 96f;

            var epBadge = new View
            {
                Position = new Position(nextX, 30),
                Size = new Size(badgeW, 42),
                BackgroundColor = epBg,
                CornerRadius = NuvioThemeTokens.UniformRadius(12f),
                CornerRadiusPolicy = VisualTransformPolicyType.Absolute,
                BorderlineWidth = 1f,
                BorderlineColor = epFg
            };
            var epLbl = new TextLabel
            {
                Size = new Size(badgeW, 42),
                Text = epEval.BadgeText,
                FontFamily = NuvioThemeTokens.PrimaryFontFamily,
                PixelSize = 17f,
                TextColor = epFg,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
            NuvioUiComponents.ApplyFontWeight(epLbl, "bold");
            epBadge.Add(epLbl);
            card.Add(epBadge);

            nextX += badgeW + 10f;
        }

        // Language / Dublado / Dual Audio / Legendado Badge
        if (!string.IsNullOrWhiteSpace(badges.LanguageLabel) && !string.IsNullOrWhiteSpace(badges.LanguageColorHex))
        {
            var langFg = NuvioThemeTokens.FromHex(badges.LanguageColorHex);
            var langBg = NuvioThemeTokens.FromHex(badges.LanguageColorHex, 0.20f);
            float langW = badges.LanguageLabel.Length >= 10 ? 132f : 108f;

            var langBadge = new View
            {
                Position = new Position(nextX, 30),
                Size = new Size(langW, 42),
                BackgroundColor = langBg,
                CornerRadius = NuvioThemeTokens.UniformRadius(12f),
                CornerRadiusPolicy = VisualTransformPolicyType.Absolute,
                BorderlineWidth = 1f,
                BorderlineColor = langFg
            };
            var langLbl = new TextLabel
            {
                Size = new Size(langW, 42),
                Text = badges.LanguageLabel,
                FontFamily = NuvioThemeTokens.PrimaryFontFamily,
                PixelSize = 16f,
                TextColor = langFg,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Ellipsis = true
            };
            NuvioUiComponents.ApplyFontWeight(langLbl, "bold");
            langBadge.Add(langLbl);
            card.Add(langBadge);

            nextX += langW + 12f;
        }

        float textX = nextX;
        float textW = MathF.Max(220f, 956f - textX);

        // Primary Title Line — prefer the real video filename when available so episode number is never hidden
        var titlePrefix = isFailed
            ? "FALHOU NA SESSÃO  ·  "
            : (isBestPick && !isAlertRow
                ? "★ MELHOR  ·  "
                : (isMismatch && _targetEpisode is > 0 ? $"OUTRO EP (pedido E{_targetEpisode.Value:00})  ·  " : string.Empty));
        var displaySource = !string.IsNullOrWhiteSpace(epEval.CleanFilename)
            ? epEval.CleanFilename!
            : CleanSingleLine(stream.DisplayTitle);
        var primaryLine = $"{titlePrefix}{displaySource}";
        var primaryLbl = new TextLabel
        {
            Position = new Position(textX, 16),
            Size = new Size(textW, 34),
            Text = primaryLine,
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 20f,
            TextColor = isAlertRow ? NuvioThemeTokens.FromHex("#FF9F9A") : Color.White,
            Ellipsis = true
        };
        card.Add(primaryLbl);

        // Secondary Spec Line (Addon • HDR/DV • Video • Audio • Size • Subtitles)
        var metaParts = new List<string>();
        if (!string.IsNullOrWhiteSpace(stream.AddonName)) metaParts.Add(stream.AddonName);
        if (!string.IsNullOrWhiteSpace(badges.HdrTag)) metaParts.Add(badges.HdrTag);
        if (!string.IsNullOrWhiteSpace(stream.Compatibility.VideoFormat)) metaParts.Add(stream.Compatibility.VideoFormat);
        if (!string.IsNullOrWhiteSpace(stream.Compatibility.AudioFormat)) metaParts.Add(stream.Compatibility.AudioFormat);
        if (stream.VideoSize is > 0) metaParts.Add(FormatBytes(stream.VideoSize.Value));
        if (stream.Subtitles.Count > 0) metaParts.Add($"{stream.Subtitles.Count} leg.");
        if (!stream.Compatibility.IsSafe) metaParts.Add("⚠ Aviso TV");

        var subLbl = new TextLabel
        {
            Position = new Position(textX, 54),
            Size = new Size(textW, 30),
            Text = string.Join("  ·  ", metaParts),
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 17f,
            TextColor = new Color(1f, 1f, 1f, 0.70f),
            Ellipsis = true
        };
        card.Add(subLbl);

        // Right Availability / Status Pill (⚡ Em Cache / ☁ Usenet / ● Online / ⏳ Baixar / ✕ Offline / ⚠ Ep. Errado)
        string rightText;
        string rightHex;
        if (isFailed)
        {
            rightText = "✕  Offline";
            rightHex = "#FF453A";
        }
        else if (isMismatch)
        {
            rightText = "⚠  Ep. Errado";
            rightHex = "#FF453A";
        }
        else
        {
            rightText = badges.AvailabilityLabel;
            rightHex = badges.AvailabilityColorHex;
        }

        var rightColor = NuvioThemeTokens.FromHex(rightHex);
        var rightBgNormal = NuvioThemeTokens.FromHex(rightHex, 0.20f);
        var rightBadge = new View
        {
            Position = new Position(972, 31),
            Size = new Size(158, 40),
            BackgroundColor = rightBgNormal,
            CornerRadius = NuvioThemeTokens.UniformRadius(20f),
            CornerRadiusPolicy = VisualTransformPolicyType.Absolute,
            BorderlineWidth = 1f,
            BorderlineColor = rightColor
        };
        var rightLbl = new TextLabel
        {
            Size = new Size(158, 40),
            Text = rightText,
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 17f,
            TextColor = rightColor,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        NuvioUiComponents.ApplyFontWeight(rightLbl, "semibold");
        rightBadge.Add(rightLbl);
        card.Add(rightBadge);

        card.FocusGained += (_, _) =>
        {
            primaryLbl.TextColor = NuvioThemeTokens.Primary;
            subLbl.TextColor = NuvioThemeTokens.TextMuted;
            rightBadge.BackgroundColor = rightColor;
            rightLbl.TextColor = NuvioThemeTokens.Primary;
        };
        card.FocusLost += (_, _) =>
        {
            primaryLbl.TextColor = isAlertRow ? NuvioThemeTokens.FromHex("#FF9F9A") : NuvioThemeTokens.TextPrimary;
            subLbl.TextColor = NuvioThemeTokens.TextSecondary;
            rightBadge.BackgroundColor = rightBgNormal;
            rightLbl.TextColor = rightColor;
        };
        card.Activated += (_, _) => StreamActivated?.Invoke(stream);

        return card;
    }

    private List<AddonStreamItem> FilterStreams(IReadOnlyList<AddonStreamItem> streams, string filter)
    {
        if (string.Equals(filter, "all", StringComparison.OrdinalIgnoreCase)) return streams.ToList();
        if (string.Equals(filter, "pt_dub", StringComparison.OrdinalIgnoreCase))
        {
            return streams.Where(s => StreamEpisodeMatcher.EvaluateDisplayBadges(s, IsStreamMarkedFailed(s)).IsPortugueseOrDub).ToList();
        }
        if (string.Equals(filter, "cached", StringComparison.OrdinalIgnoreCase))
        {
            return streams.Where(s => StreamEpisodeMatcher.EvaluateDisplayBadges(s, IsStreamMarkedFailed(s)).IsCachedOrInstant).ToList();
        }
        if (string.Equals(filter, "ep_exact", StringComparison.OrdinalIgnoreCase) && _targetEpisode is > 0)
        {
            return streams.Where(s => StreamEpisodeMatcher.EvaluateStream(s, _targetSeason, _targetEpisode).Kind == EpisodeMatchKind.Match).ToList();
        }
        if (string.Equals(filter, "4k", StringComparison.OrdinalIgnoreCase)) return streams.Where(Is4kStream).ToList();
        if (string.Equals(filter, "1080p", StringComparison.OrdinalIgnoreCase)) return streams.Where(Is1080Stream).ToList();
        if (string.Equals(filter, "safe", StringComparison.OrdinalIgnoreCase)) return streams.Where(s => s.Compatibility.IsSafe).ToList();
        if (filter.StartsWith("addon:", StringComparison.OrdinalIgnoreCase))
        {
            var name = filter["addon:".Length..];
            return streams.Where(s => string.Equals(s.AddonName, name, StringComparison.OrdinalIgnoreCase)).ToList();
        }
        return streams.ToList();
    }

    private static bool Is4kStream(AddonStreamItem s)
    {
        var text = $"{s.Name} {s.DisplayTitle}";
        return text.Contains("2160", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("4K", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("UHD", StringComparison.OrdinalIgnoreCase);
    }

    private static bool Is1080Stream(AddonStreamItem s)
    {
        var text = $"{s.Name} {s.DisplayTitle}";
        return text.Contains("1080", StringComparison.OrdinalIgnoreCase);
    }

    private static string DetectResolutionTag(AddonStreamItem s)
    {
        var text = $"{s.Name} {s.DisplayTitle}";
        if (text.Contains("2160", StringComparison.OrdinalIgnoreCase) || text.Contains("4K", StringComparison.OrdinalIgnoreCase))
            return "4K";
        if (text.Contains("1080", StringComparison.OrdinalIgnoreCase)) return "1080p";
        if (text.Contains("720", StringComparison.OrdinalIgnoreCase)) return "720p";
        return "HD";
    }

    private static string CleanSingleLine(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "Fonte de Vídeo";
        return raw.Replace('\r', ' ').Replace('\n', ' ').Trim();
    }

    private static string FormatBytes(long bytes)
    {
        double gb = bytes / (1024.0 * 1024.0 * 1024.0);
        if (gb >= 1.0) return $"{gb:0.00} GB";
        double mb = bytes / (1024.0 * 1024.0);
        return $"{mb:0} MB";
    }

    private static string Truncate(string s, int max) =>
        s.Length <= max ? s : s[..(max - 1)] + "…";
}
