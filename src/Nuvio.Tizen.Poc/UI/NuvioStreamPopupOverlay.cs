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
    private readonly List<NuvioFocusableCard> _streamRowCards = new();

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

        _scrim = NuvioUiComponents.CreateGlassScrim(0.32f);
        Add(_scrim);

        // Universal Liquid Glass Sheet matching NuvioSidebarOverlay (concentric corner radius 44px)
        _sheet = NuvioUiComponents.CreateFrostedGlassPanel(
            340f, 116f, 1240f, 848f,
            cornerRadius: 44f,
            pivotPoint: Position.PivotPointCenter);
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

        // Top-right circular Close button (borderless so it never changes shape on focus)
        _closeBtn = new NuvioFocusableCard(
            width: 52f,
            height: 52f,
            normalBackground: new Color(1f, 1f, 1f, 0.12f),
            focusedBackground: Color.White,
            focusRingColor: Color.Transparent,
            cornerRadius: 26f,
            focusedScale: 1.06f,
            borderless: true)
        {
            Position = new Position(1148, 36)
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

        // Scrollable Source Cards List (generous horizontal room so focused pill NEVER clips corners)
        _list = new NuvioVerticalList(1168f, 550f, gap: 6f)
        {
            Position = new Position(36, 232)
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
        _statusFooterLabel.TextColor = Color.White;
    }

    public void BindStreams(IReadOnlyList<AddonStreamItem> streams, int? targetSeason = null, int? targetEpisode = null, bool preserveFocus = false)
    {
        int prevIndex = preserveFocus ? GetFocusedStreamRowIndex() : -1;
        var prevFilter = preserveFocus ? _activeFilter : "all";

        _allStreams = streams;
        _targetSeason = targetSeason;
        _targetEpisode = targetEpisode;
        _activeFilter = prevFilter;
        _statusFooterLabel.TextColor = new Color(1f, 1f, 1f, 0.58f);
        _statusFooterLabel.Text = "OK Reproduzir  ·  ▲ ▼ Selecionar  ·  ◀ ▶ Filtrar  ·  Voltar Fechar";

        RebuildFilterPills();
        RebuildStreamCards(focusFirst: !preserveFocus, restoreRowIndex: prevIndex);
        RefreshSummaryLine();
    }

    private int GetFocusedStreamRowIndex()
    {
        var cur = FocusManager.Instance.GetCurrentFocusView();
        if (cur is null) return -1;
        for (int i = 0; i < _streamRowCards.Count; i++)
        {
            if (ReferenceEquals(_streamRowCards[i], cur)) return i;
        }
        return -1;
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
            $"{_allStreams.Count} fontes ({cachedCount} prontas · {safeCount} TV OK)"
        };
        if (ptCount > 0) parts.Add($"{ptCount} PT/Dub");
        if (_targetEpisode is > 0)
        {
            int exactCount = _allStreams.Count(s => StreamEpisodeMatcher.EvaluateStream(s, _targetSeason, _targetEpisode).Kind == EpisodeMatchKind.Match);
            if (exactCount > 0) parts.Add($"{exactCount} E{_targetEpisode.Value:00}");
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
            filters.Add(("pt_dub", $"PT / Dub ({countPt})"));
        }

        int countCached = _allStreams.Count(s => StreamEpisodeMatcher.EvaluateDisplayBadges(s, IsStreamMarkedFailed(s)).IsCachedOrInstant);
        if (countCached > 0 && countCached < _allStreams.Count)
        {
            filters.Add(("cached", $"Em Cache ({countCached})"));
        }

        if (_targetEpisode is > 0)
        {
            int countEpMatch = _allStreams.Count(s => StreamEpisodeMatcher.EvaluateStream(s, _targetSeason, _targetEpisode).Kind == EpisodeMatchKind.Match);
            if (countEpMatch > 0 && countEpMatch < _allStreams.Count)
            {
                filters.Add(("ep_exact", $"Só E{_targetEpisode.Value:00} ({countEpMatch})"));
            }
        }

        int count4k = _allStreams.Count(Is4kStream);
        if (count4k > 0) filters.Add(("4k", $"4K ({count4k})"));

        int count1080 = _allStreams.Count(Is1080Stream);
        if (count1080 > 0) filters.Add(("1080p", $"1080p ({count1080})"));

        int countSafe = _allStreams.Count(s => s.Compatibility.IsSafe);
        if (countSafe > 0 && countSafe < _allStreams.Count) filters.Add(("safe", $"TV OK ({countSafe})"));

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
                focusRingColor: Color.Transparent,
                cornerRadius: 22f,
                focusedScale: 1.03f,
                borderless: true);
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

    private void RebuildStreamCards(bool focusFirst, int restoreRowIndex = -1)
    {
        _list.ClearEntries();
        _streamRowCards.Clear();
        _firstStreamFocusView = null;

        var filtered = FilterStreams(_allStreams, _activeFilter);
        if (filtered.Count == 0)
        {
            _emptyOrLoadingLabel.Text = _allStreams.Count == 0
                ? "Nenhuma fonte encontrada nos addons para este título.\nAdicione/verifique seus addons ou chaves Debrid em Ajustes."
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
            var (holder, card) = CreateNuvioStreamRow(stream, isBestPick, epEval);
            cards.Add(card);
            _streamRowCards.Add(card);
            _list.AddEntry(holder, 126f, card);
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

        if (restoreRowIndex >= 0 && restoreRowIndex < cards.Count)
        {
            FocusManager.Instance.SetCurrentFocusView(cards[restoreRowIndex]);
        }
        else if (focusFirst)
        {
            FocusManager.Instance.SetCurrentFocusView(_firstStreamFocusView);
        }
    }

    private (View Holder, NuvioFocusableCard Card) CreateNuvioStreamRow(AddonStreamItem stream, bool isBestPick, StreamEpisodeEvaluation epEval)
    {
        bool isFailed = IsStreamMarkedFailed(stream);
        var badges = StreamEpisodeMatcher.EvaluateDisplayBadges(stream, isFailed);
        var parsed = StreamMetadataParser.Parse(stream, isFailed);
        bool isMismatch = epEval.Kind == EpisodeMatchKind.Mismatch;
        bool isAlertRow = isMismatch || isFailed;

        // Holder (1168x126) gives generous 16px horizontal + 5px vertical breathing room so focusedScale (1.014x) NEVER clips corners or distorts shape!
        var holder = new View
        {
            Size = new Size(1168f, 126f),
            BackgroundColor = Color.Transparent
        };

        const float cardW = 1136f;
        const float cardH = 116f;
        var card = new NuvioFocusableCard(
            width: cardW,
            height: cardH,
            normalBackground: isAlertRow ? NuvioThemeTokens.FromHex("#2C1A1A", 0.86f) : new Color(1f, 1f, 1f, 0.08f),
            focusedBackground: NuvioThemeTokens.Accent,
            focusRingColor: Color.Transparent,
            cornerRadius: 28f,
            focusedScale: 1.014f,
            borderless: true,
            enableDepthShadow: false)
        {
            Position = new Position(16f, 5f)
        };
        holder.Add(card);

        var focusInverters = new List<Action<bool>>();

        // ── Linha 1: Nome limpo da mídia / release + selo de melhor escolha / alerta + tamanho & status minimalista ──
        var titlePrefix = isFailed
            ? "FALHOU  ·  "
            : (isBestPick && !isAlertRow
                ? "★  "
                : (isMismatch && _targetEpisode is > 0 ? $"OUTRO EP (pedido E{_targetEpisode.Value:00})  ·  " : string.Empty));
        var primaryLine = $"{titlePrefix}{parsed.CleanName}";

        var primaryLbl = new TextLabel
        {
            Position = new Position(26, 12),
            Size = new Size(804, 32),
            Text = primaryLine,
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 22f,
            TextColor = isAlertRow ? NuvioThemeTokens.FromHex("#FF9F9A") : Color.White,
            VerticalAlignment = VerticalAlignment.Center,
            Ellipsis = true
        };
        NuvioUiComponents.ApplyFontWeight(primaryLbl, "extraBold");
        card.Add(primaryLbl);

        // Tamanho do arquivo limpo ao lado do status (ex.: 14.2 GB)
        TextLabel? sizeLbl = null;
        if (parsed.FileSizeBytes is > 0)
        {
            sizeLbl = new TextLabel
            {
                Position = new Position(836, 13),
                Size = new Size(116, 30),
                Text = StreamMetadataParser.FormatBytes(parsed.FileSizeBytes.Value),
                FontFamily = NuvioThemeTokens.PrimaryFontFamily,
                PixelSize = 18f,
                TextColor = new Color(1f, 1f, 1f, 0.78f),
                HorizontalAlignment = HorizontalAlignment.End,
                VerticalAlignment = VerticalAlignment.Center
            };
            NuvioUiComponents.ApplyFontWeight(sizeLbl, "bold");
            card.Add(sizeLbl);
        }

        // Status minimalista monocromático à direita (sem verdes chamativos; vermelho apenas para erro real)
        string rightText;
        bool isErrorPill = isFailed || isMismatch;
        if (isFailed)
        {
            rightText = "Offline";
        }
        else if (isMismatch)
        {
            rightText = "Ep. Errado";
        }
        else
        {
            rightText = badges.Availability switch
            {
                StreamEpisodeMatcher.StreamAvailabilityKind.Cached => "Em Cache",
                StreamEpisodeMatcher.StreamAvailabilityKind.Usenet => "Usenet",
                StreamEpisodeMatcher.StreamAvailabilityKind.Direct => "Online",
                StreamEpisodeMatcher.StreamAvailabilityKind.Uncached => "Debrid",
                _ => "P2P"
            };
        }

        var rightTextNormal = isErrorPill ? NuvioThemeTokens.Error : new Color(1f, 1f, 1f, 0.88f);
        var rightBgNormal = isErrorPill ? NuvioThemeTokens.FromHex("#FF453A", 0.16f) : new Color(1f, 1f, 1f, 0.12f);
        var rightBgFocused = isErrorPill ? NuvioThemeTokens.Error : NuvioThemeTokens.FromHex("#1C1C1E");
        var rightTextFocused = isErrorPill ? Color.White : Color.White;

        var rightBadge = new View
        {
            Position = new Position(966, 13),
            Size = new Size(144, 32),
            BackgroundColor = rightBgNormal,
            CornerRadius = NuvioThemeTokens.UniformRadius(16f),
            CornerRadiusPolicy = VisualTransformPolicyType.Absolute
        };
        var rightLbl = new TextLabel
        {
            Size = new Size(144, 32),
            Text = rightText,
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 15f,
            TextColor = rightTextNormal,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        NuvioUiComponents.ApplyFontWeight(rightLbl, "bold");
        rightBadge.Add(rightLbl);
        card.Add(rightBadge);

        // ── Linha 2: Símbolos técnicos minimalistas monocromáticos (4K, Dolby VISION, Dolby ATMOS, WEB-DL, HEVC, 5.1, PT-BR, CC, SDH) ──
        float badgeX = 26f;
        const float badgeY = 49f;
        const float badgeGap = 8f;
        const float maxBadgeRight = 1110f;

        void TryAddSpecBadge(string text, bool filled = false, Color? accent = null)
        {
            if (string.IsNullOrWhiteSpace(text) || badgeX >= maxBadgeRight - 44f) return;
            var (view, w, onFocus) = NuvioUiComponents.CreateTechSpecBadge(text, badgeX, badgeY, filled: filled, accentColor: accent, height: 26f);
            if (badgeX + w > maxBadgeRight)
            {
                view.Dispose();
                return;
            }
            card.Add(view);
            focusInverters.Add(onFocus);
            badgeX += w + badgeGap;
        }

        void TryAddDolbyBadge(string sub)
        {
            if (badgeX + 76f > maxBadgeRight) return;
            var (view, w, onFocus) = NuvioUiComponents.CreateDolbyWordmarkBadge(sub, badgeX, badgeY - 1f, height: 28f);
            card.Add(view);
            focusInverters.Add(onFocus);
            badgeX += w + badgeGap;
        }

        // 1. Resolução em caixa preenchida limpa (igual [4K] da foto)
        var resTag = parsed.Resolution ?? DetectResolutionTag(stream);
        TryAddSpecBadge(resTag, filled: true);

        // 2. Dolby Vision & HDR
        if (parsed.HasDolbyVision) TryAddDolbyBadge("VISION");
        if (!string.IsNullOrWhiteSpace(parsed.HdrFormat)) TryAddSpecBadge(parsed.HdrFormat!);

        // 3. Qualidade / origem (WEB-DL, REMUX, BluRay, WEBRip, HDTV)
        if (!string.IsNullOrWhiteSpace(parsed.Quality)) TryAddSpecBadge(parsed.Quality!);

        // 4. Dolby Atmos & Áudio / Canais (DD+, TrueHD, DTS-HD, 5.1, 7.1)
        if (parsed.HasDolbyAtmos) TryAddDolbyBadge("ATMOS");
        if (!string.IsNullOrWhiteSpace(parsed.AudioCodec)) TryAddSpecBadge(parsed.AudioCodec!);
        if (!string.IsNullOrWhiteSpace(parsed.AudioChannels)) TryAddSpecBadge(parsed.AudioChannels!);

        // 5. Codec de vídeo (HEVC, AV1, H.264) & 10-bit / IMAX
        if (!string.IsNullOrWhiteSpace(parsed.VideoCodec)) TryAddSpecBadge(parsed.VideoCodec!);
        if (parsed.HasTenBit) TryAddSpecBadge("10-BIT");
        if (parsed.HasImax) TryAddSpecBadge("IMAX");

        // 6. Idioma limpo monocromático (PT-BR, DUAL, LEG, EN — sem verde chamativo)
        if (!string.IsNullOrWhiteSpace(parsed.LanguageTag))
        {
            TryAddSpecBadge(parsed.LanguageTag!);
        }

        // 7. Episódio verificado (monocromático; só destaca vermelho em divergência real)
        if (!string.IsNullOrWhiteSpace(epEval.BadgeText))
        {
            Color? epAccent = epEval.Kind == EpisodeMatchKind.Mismatch ? NuvioThemeTokens.Error : null;
            var cleanEpBadge = epEval.BadgeText.Replace("✓ ", string.Empty).Replace("⚠ ", string.Empty).Replace("📦 ", string.Empty).Trim();
            TryAddSpecBadge(cleanEpBadge, accent: epAccent);
        }

        // 8. CC / SDH
        if (parsed.HasSubtitlesHint) TryAddSpecBadge("CC");
        if (parsed.HasSdhHint) TryAddSpecBadge("SDH");

        // ── Linha 3: Origem organizada (Addon · Debrid · Grupo · Edição · Seeders · Legendas · Nome do arquivo) ──
        var metaParts = new List<string>();
        if (!string.IsNullOrWhiteSpace(stream.AddonName)) metaParts.Add(stream.AddonName);
        if (!string.IsNullOrWhiteSpace(stream.DebridCacheProvider)) metaParts.Add(stream.DebridCacheProvider!);
        else if (!string.IsNullOrWhiteSpace(parsed.DebridService)) metaParts.Add(parsed.DebridService!);
        if (!string.IsNullOrWhiteSpace(parsed.ReleaseGroup)) metaParts.Add(parsed.ReleaseGroup!);
        if (!string.IsNullOrWhiteSpace(parsed.Edition)) metaParts.Add(parsed.Edition!);
        if (parsed.Seeders is > 0) metaParts.Add($"{parsed.Seeders} seeds");
        if (stream.Subtitles.Count > 0) metaParts.Add($"{stream.Subtitles.Count} leg.");
        if (!stream.Compatibility.IsSafe) metaParts.Add("Aviso TV");
        if (!string.IsNullOrWhiteSpace(parsed.RawFilename) &&
            !string.Equals(parsed.RawFilename, parsed.CleanName, StringComparison.OrdinalIgnoreCase))
        {
            metaParts.Add(parsed.RawFilename!);
        }

        var subLbl = new TextLabel
        {
            Position = new Position(26, 82),
            Size = new Size(1084, 24),
            Text = string.Join("  ·  ", metaParts),
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 16.5f,
            TextColor = new Color(1f, 1f, 1f, 0.64f),
            VerticalAlignment = VerticalAlignment.Center,
            Ellipsis = true
        };
        NuvioUiComponents.ApplyFontWeight(subLbl, "semibold");
        card.Add(subLbl);

        card.FocusGained += (_, _) =>
        {
            primaryLbl.TextColor = NuvioThemeTokens.Primary;
            if (sizeLbl is not null) sizeLbl.TextColor = NuvioThemeTokens.FromHex("#2C2C2E");
            subLbl.TextColor = NuvioThemeTokens.FromHex("#48484A");
            rightBadge.BackgroundColor = rightBgFocused;
            rightLbl.TextColor = rightTextFocused;
            foreach (var inv in focusInverters) inv(true);
        };
        card.FocusLost += (_, _) =>
        {
            primaryLbl.TextColor = isAlertRow ? NuvioThemeTokens.FromHex("#FF9F9A") : NuvioThemeTokens.TextPrimary;
            if (sizeLbl is not null) sizeLbl.TextColor = new Color(1f, 1f, 1f, 0.78f);
            subLbl.TextColor = new Color(1f, 1f, 1f, 0.64f);
            rightBadge.BackgroundColor = rightBgNormal;
            rightLbl.TextColor = rightTextNormal;
            foreach (var inv in focusInverters) inv(false);
        };
        card.Activated += (_, _) => StreamActivated?.Invoke(stream);

        return (holder, card);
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

    private static string Truncate(string s, int max) =>
        s.Length <= max ? s : s[..(max - 1)] + "…";
}
