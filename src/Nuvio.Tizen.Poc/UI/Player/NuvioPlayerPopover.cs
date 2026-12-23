using Nuvio.Tizen.Core.Localization;
using Nuvio.Tizen.Core.Models;
using Nuvio.Tizen.Core.Subtitles;
using Nuvio.Tizen.Poc.Player;
using Nuvio.Tizen.Poc.Theme;
using Tizen.NUI;
using Tizen.NUI.BaseComponents;

namespace Nuvio.Tizen.Poc.UI.Player;

/// <summary>
/// Nuvio TV (tvOS 18 Liquid Glass) Floating Minimalist Popover Menu for Player:
/// Matches Photos 1 & 4 pixel-for-pixel:
/// - Floats right above the bottom-right circular icon buttons (Legendas / Áudio / Fontes)
/// - Frosted glass capsule (#2C2C2E translucent + GPU BackgroundBlur + depth shadow)
/// - Pure WHITE focused pill with BLACK checkmark/text/badges ([5.1], [Atmos], [AD], [Forced], [4K])
/// - Legendas root view: ✓ Ativado / Desativado / divider / Idioma › / Estilo ›
/// - Áudio view: Original + organized Portuguese language names + [5.1]/[AD] badges
/// - Fontes / Addons view: organized addon streams with [4K]/[1080p] badge & active checkmark
/// </summary>
public sealed class NuvioPlayerPopover : View
{
    public enum PopoverMode
    {
        None,
        SubtitlesRoot,
        SubtitlesLanguage,
        SubtitlesStyle,
        Audio,
        Sources,
        VideoOptions,
        VideoSpeed,
        VideoAspect
    }

    private sealed record PopoverEntry(
        string Title,
        string? Subtitle,
        string? Badge,
        bool IsChecked,
        bool HasChevron,
        bool PrecededByDivider,
        Action OnSelect);

    private const float CardWidth = 486f;
    private const float CardX = 1364f;
    private const float CardBottomY = 824f;
    private const float MaxListHeight = 456f;

    private readonly View _card;
    private readonly TextLabel _headerLabel;
    private readonly View _listViewport;
    private readonly View _listTrack;
    private readonly List<NuvioFocusableCard> _itemButtons = new();
    private readonly List<float> _itemTopY = new();
    private readonly List<float> _itemHeight = new();

    private PopoverMode _mode = PopoverMode.None;
    private TizenPlayerController? _player;
    private PlayerTelemetrySnapshot? _lastSnap;
    private IReadOnlyList<AddonStreamItem> _streams = Array.Empty<AddonStreamItem>();
    private SubtitleStyleConfig _subStyle = new(36, "#FFFFFF", 0.0f, false, true, "#000000", 1.0f, 6);
    private string _activeStreamKey = string.Empty;
    private string? _lastAutoSyncFeedback;
    private Animation? _scrollAnim;

    public bool IsOpen => Visibility && _mode != PopoverMode.None;
    public PopoverMode CurrentMode => _mode;

    public event Action? Closed;
    public event Action<AddonStreamItem>? SourceSelected;
    public event Action<SubtitleStyleConfig>? StyleChanged;
    public event Action<float>? PlaybackSpeedSelected;
    public event Action<int>? AspectModeSelected;
    public event Action? InteractionTouched;

    public NuvioPlayerPopover()
    {
        Size = new Size(NuvioThemeTokens.ViewportWidth, NuvioThemeTokens.ViewportHeight);
        Position = new Position(0, 0);
        BackgroundColor = Color.Transparent;

        // Exact same Nuvio TV Liquid Glass capsule as Home Sidebar (#1C1C1E @ 0.78, radius 38, ZERO outer border)
        _card = new View
        {
            Position = new Position(CardX, 340f),
            Size = new Size(CardWidth, 420f),
            BackgroundColor = NuvioThemeTokens.FromHex("#1C1C1E", 0.78f),
            CornerRadius = NuvioThemeTokens.UniformRadius(38f),
            CornerRadiusPolicy = VisualTransformPolicyType.Absolute,
            BorderlineWidth = 0f
        };
        UiAnimationHelper.TryApplyBackgroundBlur(_card, 38f);
        NuvioUiComponents.ApplyDepthShadow(_card, blurRadius: 34f, opacity: 0.62f, offsetY: 16f, extents: 6f);
        Add(_card);

        _headerLabel = new TextLabel
        {
            Position = new Position(32, 24),
            Size = new Size(CardWidth - 64f, 30),
            Text = "Legendas",
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 20f,
            TextColor = new Color(1f, 1f, 1f, 0.72f),
            VerticalAlignment = VerticalAlignment.Center
        };
        NuvioUiComponents.ApplyFontWeight(_headerLabel, "semibold");
        _card.Add(_headerLabel);

        // Full-width viewport with generous horizontal inset on inner pills so focusedScale NEVER clips the oval edges!
        _listViewport = new View
        {
            Position = new Position(0, 62),
            Size = new Size(CardWidth, 340f),
            BackgroundColor = Color.Transparent,
            ClippingMode = ClippingModeType.ClipToBoundingBox
        };
        _listTrack = new View
        {
            Position = new Position(0, 0),
            Size = new Size(CardWidth, 340f),
            BackgroundColor = Color.Transparent
        };
        _listViewport.Add(_listTrack);
        _card.Add(_listViewport);

        Hide();
    }

    public void BindContext(
        TizenPlayerController player,
        PlayerTelemetrySnapshot? snap,
        IReadOnlyList<AddonStreamItem> streams,
        string activeStreamKey,
        SubtitleStyleConfig subStyle)
    {
        _player = player;
        _lastSnap = snap;
        _streams = streams;
        _activeStreamKey = activeStreamKey;
        _subStyle = subStyle;
    }

    public void OpenSubtitles()
    {
        _mode = PopoverMode.SubtitlesRoot;
        RebuildCurrentMode();
    }

    public void OpenAudio()
    {
        _mode = PopoverMode.Audio;
        RebuildCurrentMode();
    }

    public void OpenSources()
    {
        _mode = PopoverMode.Sources;
        RebuildCurrentMode();
    }

    public void OpenVideoOptions()
    {
        _mode = PopoverMode.VideoOptions;
        RebuildCurrentMode();
    }

    public bool HandleBack()
    {
        if (!IsOpen) return false;
        if (_mode is PopoverMode.SubtitlesLanguage or PopoverMode.SubtitlesStyle)
        {
            _mode = PopoverMode.SubtitlesRoot;
            RebuildCurrentMode();
            return true;
        }
        if (_mode is PopoverMode.VideoSpeed or PopoverMode.VideoAspect)
        {
            _mode = PopoverMode.VideoOptions;
            RebuildCurrentMode();
            return true;
        }
        Close(notifyCaller: true);
        return true;
    }

    public void Close(bool notifyCaller = true)
    {
        if (!Visibility && _mode == PopoverMode.None) return;
        foreach (var b in _itemButtons) b.Focusable = false;
        _mode = PopoverMode.None;
        Hide();
        if (notifyCaller) Closed?.Invoke();
    }

    private void RebuildCurrentMode()
    {
        var entries = new List<PopoverEntry>();
        switch (_mode)
        {
            case PopoverMode.SubtitlesRoot:
                _headerLabel.Text = L.T("player.subtitles");
                BuildSubtitlesRootEntries(entries);
                break;
            case PopoverMode.SubtitlesLanguage:
                _headerLabel.Text = L.T("player.subtitles_language");
                BuildSubtitlesLanguageEntries(entries);
                break;
            case PopoverMode.SubtitlesStyle:
                _headerLabel.Text = L.T("player.subtitles_style_sync");
                BuildSubtitlesStyleEntries(entries);
                break;
            case PopoverMode.Audio:
                _headerLabel.Text = L.T("player.audio");
                BuildAudioEntries(entries);
                break;
            case PopoverMode.Sources:
                _headerLabel.Text = L.T("player.sources_addons");
                BuildSourcesEntries(entries);
                break;
            case PopoverMode.VideoOptions:
                _headerLabel.Text = L.T("player.video_options");
                BuildVideoOptionsEntries(entries);
                break;
            case PopoverMode.VideoSpeed:
                _headerLabel.Text = L.T("player.playback_speed");
                BuildVideoSpeedEntries(entries);
                break;
            case PopoverMode.VideoAspect:
                _headerLabel.Text = L.T("player.aspect_ratio");
                BuildVideoAspectEntries(entries);
                break;
        }

        RenderEntries(entries);
    }

    private void BuildSubtitlesRootEntries(List<PopoverEntry> entries)
    {
        var snap = _lastSnap;
        bool isSubOn = snap is not null &&
                       (snap.SelectedSubtitleTrack >= 0 || snap.SelectedExternalSubtitleIndex >= 0 ||
                        !string.Equals(snap.SubtitleTrackLabel, "Off", StringComparison.OrdinalIgnoreCase));
        var activeLangDisplay = isSubOn && !string.IsNullOrWhiteSpace(snap?.SubtitleTrackLabel)
            ? snap!.SubtitleTrackLabel
            : L.T("common.disabled");
        var styleDisplay = DescribeStylePreset(_subStyle);

        entries.Add(new PopoverEntry(
            Title: L.T("common.enabled"),
            Subtitle: null,
            Badge: null,
            IsChecked: isSubOn,
            HasChevron: false,
            PrecededByDivider: false,
            OnSelect: () =>
            {
                if (!isSubOn && _player is not null)
                {
                    _player.ToggleSubtitlesEnabled();
                }
                Close(notifyCaller: true);
            }));

        entries.Add(new PopoverEntry(
            Title: L.T("common.disabled"),
            Subtitle: null,
            Badge: null,
            IsChecked: !isSubOn,
            HasChevron: false,
            PrecededByDivider: false,
            OnSelect: () =>
            {
                _player?.DisableAllSubtitles();
                Close(notifyCaller: true);
            }));

        entries.Add(new PopoverEntry(
            Title: L.T("player.sub_language"),
            Subtitle: activeLangDisplay,
            Badge: null,
            IsChecked: false,
            HasChevron: true,
            PrecededByDivider: true,
            OnSelect: () =>
            {
                _mode = PopoverMode.SubtitlesLanguage;
                RebuildCurrentMode();
            }));

        entries.Add(new PopoverEntry(
            Title: L.T("player.sub_style"),
            Subtitle: styleDisplay,
            Badge: null,
            IsChecked: false,
            HasChevron: true,
            PrecededByDivider: false,
            OnSelect: () =>
            {
                _mode = PopoverMode.SubtitlesStyle;
                RebuildCurrentMode();
            }));
    }

    private void BuildSubtitlesLanguageEntries(List<PopoverEntry> entries)
    {
        entries.Add(new PopoverEntry(
            Title: L.T("player.sub_back"),
            Subtitle: null,
            Badge: null,
            IsChecked: false,
            HasChevron: false,
            PrecededByDivider: false,
            OnSelect: () =>
            {
                _mode = PopoverMode.SubtitlesRoot;
                RebuildCurrentMode();
            }));

        var snap = _lastSnap;
        int selEmb = snap?.SelectedSubtitleTrack ?? -1;
        int selExt = snap?.SelectedExternalSubtitleIndex ?? -1;

        var embedded = snap?.EmbeddedSubtitleTracks ?? new List<PlayerTrackOption>();
        var external = _player?.AvailableExternalSubtitles ?? Array.Empty<ExternalSubtitleItem>();

        // Sort embedded tracks with Portuguese first, then English, then alphabetical
        var sortedEmb = embedded
            .OrderBy(t => LanguageSortOrder(t.Language))
            .ThenBy(t => t.IsForced ? 0 : 1)
            .ThenBy(t => t.Index)
            .ToList();

        bool dividerAdded = false;
        foreach (var t in sortedEmb)
        {
            var idx = t.Index;
            var pretty = t.DisplayName ?? TrackLanguageHelper.FormatLanguageName(t.Language, idx + 1);
            var badge = t.IsForced ? "FORCED" : (TrackLanguageHelper.IsSdhIndicator(t.Label) ? "CC" : null);
            entries.Add(new PopoverEntry(
                Title: pretty,
                Subtitle: L.T("player.sub_embedded"),
                Badge: badge,
                IsChecked: selEmb == idx && selExt < 0,
                HasChevron: false,
                PrecededByDivider: !dividerAdded,
                OnSelect: () =>
                {
                    _player?.SelectEmbeddedSubtitleTrack(idx);
                    Close(notifyCaller: true);
                }));
            dividerAdded = true;
        }

        // Organize external subtitles cleanly (Portuguese first, then English, max 18 entries)
        var sortedExt = external
            .Select((item, idx) => (Item: item, Index: idx))
            .OrderBy(x => LanguageSortOrder(x.Item.Lang + " " + x.Item.Label))
            .ThenBy(x => TrackLanguageHelper.IsForcedIndicator(x.Item.Label + " " + x.Item.Url) ? 0 : 1)
            .Take(18)
            .ToList();

        bool extDividerAdded = false;
        foreach (var (item, idx) in sortedExt)
        {
            var extVariant = TrackLanguageHelper.DetectTrackLanguageVariant(item.Lang, item.Label, item.Url);
            var pretty = TrackLanguageHelper.FormatLanguageName(string.IsNullOrEmpty(extVariant) ? item.Lang : extVariant);
            bool forced = TrackLanguageHelper.IsForcedIndicator(item.Label + " " + item.Url);
            bool sdh = TrackLanguageHelper.IsSdhIndicator(item.Label);
            var badge = forced ? "FORCED" : (sdh ? "SDH" : null);
            var sub = item.Url.Contains("youtube.com", StringComparison.OrdinalIgnoreCase)
                ? (item.Label.Contains("Traduzida", StringComparison.OrdinalIgnoreCase) ? "YouTube · Traduzida" : "YouTube")
                : (item.Url.Contains("opensubtitles", StringComparison.OrdinalIgnoreCase) ? "OpenSubtitles" : "Addon");

            entries.Add(new PopoverEntry(
                Title: pretty,
                Subtitle: sub,
                Badge: badge,
                IsChecked: selExt == idx,
                HasChevron: false,
                PrecededByDivider: !extDividerAdded,
                OnSelect: () =>
                {
                    _player?.SelectExternalSubtitle(idx);
                    Close(notifyCaller: true);
                }));
            extDividerAdded = true;
        }

        if (sortedEmb.Count == 0 && sortedExt.Count == 0)
        {
            entries.Add(new PopoverEntry(
                Title: L.T("player.sub_none"),
                Subtitle: L.T("player.sub_none_desc"),
                Badge: null,
                IsChecked: false,
                HasChevron: false,
                PrecededByDivider: true,
                OnSelect: () => Close(notifyCaller: true)));
        }
    }

    private void BuildSubtitlesStyleEntries(List<PopoverEntry> entries)
    {
        entries.Add(new PopoverEntry(
            Title: L.T("player.sub_back"),
            Subtitle: null,
            Badge: null,
            IsChecked: false,
            HasChevron: false,
            PrecededByDivider: false,
            OnSelect: () =>
            {
                _mode = PopoverMode.SubtitlesRoot;
                RebuildCurrentMode();
            }));

        bool isTransparentBg = _subStyle.BackgroundAlpha <= 0.15f && _subStyle.ColorHex.Equals("#FFFFFF", StringComparison.OrdinalIgnoreCase);
        bool isDarkBg = _subStyle.BackgroundAlpha > 0.15f && _subStyle.ColorHex.Equals("#FFFFFF", StringComparison.OrdinalIgnoreCase);
        bool isYellow = _subStyle.ColorHex.Equals("#FFD60A", StringComparison.OrdinalIgnoreCase);

        entries.Add(new PopoverEntry(
            Title: L.T("player.sub_transparent"),
            Subtitle: L.T("player.sub_transparent_desc"),
            Badge: null,
            IsChecked: isTransparentBg,
            HasChevron: false,
            PrecededByDivider: true,
            OnSelect: () =>
            {
                _subStyle = _subStyle with { ColorHex = "#FFFFFF", BackgroundAlpha = 0.0f, OutlineEnabled = true };
                StyleChanged?.Invoke(_subStyle);
                RebuildCurrentMode();
            }));

        entries.Add(new PopoverEntry(
            Title: L.T("player.sub_dark_bg"),
            Subtitle: L.T("player.sub_dark_bg_desc"),
            Badge: null,
            IsChecked: isDarkBg,
            HasChevron: false,
            PrecededByDivider: false,
            OnSelect: () =>
            {
                _subStyle = _subStyle with { ColorHex = "#FFFFFF", BackgroundAlpha = 0.68f, OutlineEnabled = true };
                StyleChanged?.Invoke(_subStyle);
                RebuildCurrentMode();
            }));

        entries.Add(new PopoverEntry(
            Title: L.T("player.sub_yellow"),
            Subtitle: L.T("player.sub_yellow_desc"),
            Badge: null,
            IsChecked: isYellow,
            HasChevron: false,
            PrecededByDivider: false,
            OnSelect: () =>
            {
                _subStyle = _subStyle with { ColorHex = "#FFD60A", BackgroundAlpha = 0.0f, OutlineEnabled = true };
                StyleChanged?.Invoke(_subStyle);
                RebuildCurrentMode();
            }));

        int nextSize = _subStyle.FontSize >= 46 ? 30 : _subStyle.FontSize + 6;
        entries.Add(new PopoverEntry(
            Title: L.F("player.sub_font_size", _subStyle.FontSize),
            Subtitle: L.T("player.sub_font_size_hint"),
            Badge: null,
            IsChecked: false,
            HasChevron: false,
            PrecededByDivider: true,
            OnSelect: () =>
            {
                _subStyle = _subStyle with { FontSize = nextSize };
                StyleChanged?.Invoke(_subStyle);
                RebuildCurrentMode();
            }));

        entries.Add(new PopoverEntry(
            Title: L.T("player.sub_auto_sync"),
            Subtitle: !string.IsNullOrWhiteSpace(_lastAutoSyncFeedback) ? _lastAutoSyncFeedback : L.T("player.sub_auto_sync_hint"),
            Badge: "AUTO",
            IsChecked: false,
            HasChevron: false,
            PrecededByDivider: true,
            OnSelect: () =>
            {
                if (_player is not null)
                {
                    var res = _player.AutoSyncExternalSubtitle();
                    _lastAutoSyncFeedback = res.Reason;
                    if (res.Success && _lastSnap is not null)
                    {
                        _lastSnap = _lastSnap with { SubtitleDelayMs = res.SuggestedDelayMs };
                    }
                }
                RebuildCurrentMode();
            }));

        int delayMs = _lastSnap?.SubtitleDelayMs ?? 0;
        entries.Add(new PopoverEntry(
            Title: L.T("player.sub_delay_minus"),
            Subtitle: L.F("player.sub_delay_current", delayMs.ToString("+#;-#;0")),
            Badge: null,
            IsChecked: false,
            HasChevron: false,
            PrecededByDivider: false,
            OnSelect: () =>
            {
                _player?.AdjustSubtitleDelay(-500);
                if (_lastSnap is not null) _lastSnap = _lastSnap with { SubtitleDelayMs = delayMs - 500 };
                RebuildCurrentMode();
            }));

        entries.Add(new PopoverEntry(
            Title: L.T("player.sub_delay_plus"),
            Subtitle: delayMs != 0 ? L.T("player.sub_delay_advance") : L.T("player.sub_delay_auto"),
            Badge: null,
            IsChecked: false,
            HasChevron: false,
            PrecededByDivider: false,
            OnSelect: () =>
            {
                _player?.AdjustSubtitleDelay(+500);
                if (_lastSnap is not null) _lastSnap = _lastSnap with { SubtitleDelayMs = delayMs + 500 };
                RebuildCurrentMode();
            }));
    }

    private void BuildVideoOptionsEntries(List<PopoverEntry> entries)
    {
        float speed = _player?.PlaybackSpeed ?? _lastSnap?.PlaybackSpeed ?? 1.0f;
        string speedLabel = $"{speed:0.##}x";
        string aspectLabel = _player?.AspectModeLabel ?? _lastSnap?.DisplayMode ?? TizenPlayerController.AspectModeDefs[0].Label;

        entries.Add(new PopoverEntry(
            Title: L.T("player.playback_speed"),
            Subtitle: speedLabel,
            Badge: speedLabel,
            IsChecked: false,
            HasChevron: true,
            PrecededByDivider: false,
            OnSelect: () =>
            {
                _mode = PopoverMode.VideoSpeed;
                RebuildCurrentMode();
            }));

        entries.Add(new PopoverEntry(
            Title: L.T("player.aspect_ratio"),
            Subtitle: aspectLabel,
            Badge: null,
            IsChecked: false,
            HasChevron: true,
            PrecededByDivider: false,
            OnSelect: () =>
            {
                _mode = PopoverMode.VideoAspect;
                RebuildCurrentMode();
            }));
    }

    private void BuildVideoSpeedEntries(List<PopoverEntry> entries)
    {
        entries.Add(new PopoverEntry(
            Title: L.T("player.video_back"),
            Subtitle: null,
            Badge: null,
            IsChecked: false,
            HasChevron: false,
            PrecededByDivider: false,
            OnSelect: () =>
            {
                _mode = PopoverMode.VideoOptions;
                RebuildCurrentMode();
            }));

        float current = _player?.PlaybackSpeed ?? _lastSnap?.PlaybackSpeed ?? 1.0f;
        bool first = true;
        foreach (var rate in TizenPlayerController.PlaybackSpeeds)
        {
            float captured = rate;
            bool isSelected = Math.Abs(current - captured) < 0.02f;
            entries.Add(new PopoverEntry(
                Title: $"{captured:0.##}x",
                Subtitle: null,
                Badge: Math.Abs(captured - 1.0f) < 0.01f ? "1x" : null,
                IsChecked: isSelected,
                HasChevron: false,
                PrecededByDivider: first,
                OnSelect: () =>
                {
                    _player?.SetPlaybackSpeed(captured);
                    PlaybackSpeedSelected?.Invoke(captured);
                    Close(notifyCaller: true);
                }));
            first = false;
        }
    }

    private void BuildVideoAspectEntries(List<PopoverEntry> entries)
    {
        entries.Add(new PopoverEntry(
            Title: L.T("player.video_back"),
            Subtitle: null,
            Badge: null,
            IsChecked: false,
            HasChevron: false,
            PrecededByDivider: false,
            OnSelect: () =>
            {
                _mode = PopoverMode.VideoOptions;
                RebuildCurrentMode();
            }));

        int currentIdx = _player?.AspectModeIndex ?? _lastSnap?.AspectModeIndex ?? 0;
        for (int i = 0; i < TizenPlayerController.AspectModeDefs.Length; i++)
        {
            int captured = i;
            var def = TizenPlayerController.AspectModeDefs[i];
            entries.Add(new PopoverEntry(
                Title: def.Label,
                Subtitle: null,
                Badge: null,
                IsChecked: currentIdx == captured,
                HasChevron: false,
                PrecededByDivider: i == 0,
                OnSelect: () =>
                {
                    _player?.SetAspectMode(captured);
                    AspectModeSelected?.Invoke(captured);
                    Close(notifyCaller: true);
                }));
        }
    }

    private void BuildAudioEntries(List<PopoverEntry> entries)
    {
        var snap = _lastSnap;
        var tracks = snap?.AudioTracks ?? new List<PlayerTrackOption>();
        int selected = snap?.SelectedAudioTrack ?? -1;

        if (tracks.Count == 0)
        {
            var fallbackBadge = TrackLanguageHelper.DetectAudioChannelBadge(snap?.AudioChannels ?? 0, snap?.AudioCodec);
            entries.Add(new PopoverEntry(
                Title: L.T("player.audio_default"),
                Subtitle: null,
                Badge: fallbackBadge,
                IsChecked: true,
                HasChevron: false,
                PrecededByDivider: false,
                OnSelect: () => Close(notifyCaller: true)));
            return;
        }

        // Keep Original first, then Português (Brasil), then Inglês, then rest (like Photo 4!)
        var ordered = tracks
            .OrderBy(t => t.IsOriginal ? 0 : 1)
            .ThenBy(t => LanguageSortOrder(t.Language))
            .ThenBy(t => t.IsAudioDescription ? 1 : 0)
            .ThenBy(t => t.Index)
            .ToList();

        foreach (var t in ordered)
        {
            int idx = t.Index;
            var name = t.DisplayName ?? TrackLanguageHelper.FormatLanguageName(t.Language, idx + 1);
            var badge = t.IsAudioDescription ? "AD" : t.ChannelBadge;
            entries.Add(new PopoverEntry(
                Title: name,
                Subtitle: null,
                Badge: badge,
                IsChecked: selected == idx,
                HasChevron: false,
                PrecededByDivider: false,
                OnSelect: () =>
                {
                    _player?.SelectAudioTrack(idx);
                    Close(notifyCaller: true);
                }));
        }
    }

    private void BuildSourcesEntries(List<PopoverEntry> entries)
    {
        if (_streams.Count == 0)
        {
            entries.Add(new PopoverEntry(
                Title: L.T("player.sources_none"),
                Subtitle: L.T("player.sources_none_desc"),
                Badge: null,
                IsChecked: true,
                HasChevron: false,
                PrecededByDivider: false,
                OnSelect: () => Close(notifyCaller: true)));
            return;
        }

        foreach (var stream in _streams.Take(24))
        {
            var captured = stream;
            var streamKey = $"{stream.AddonName}|{stream.Name}|{stream.Url ?? stream.InfoHash}";
            bool isActive = string.Equals(streamKey, _activeStreamKey, StringComparison.OrdinalIgnoreCase);

            var raw = $"{stream.Name} {stream.DisplayTitle}".ToUpperInvariant();
            var titleParts = new List<string> { !string.IsNullOrWhiteSpace(stream.AddonName) ? stream.AddonName : "Addon" };
            var qBadge = ExtractQualityBadge(raw);
            if (!string.IsNullOrWhiteSpace(qBadge)) titleParts.Add(qBadge);
            if (stream.VideoSize is > 0) titleParts.Add(PlayerVisualHelper.FormatFileSize(stream.VideoSize));
            if (raw.Contains("DUBLADO") || raw.Contains("PT-BR") || raw.Contains("PTBR") || raw.Contains("PORTUGUES"))
                titleParts.Add("PT-BR");
            else if (raw.Contains("DUAL"))
                titleParts.Add("Dual");
            else if (raw.Contains("MULTI"))
                titleParts.Add("Multi");
            var title = string.Join(" · ", titleParts);

            var techTags = new List<string>();
            if (raw.Contains("DOLBY VISION") || raw.Contains("DOVI")) techTags.Add("DV");
            else if (raw.Contains("HDR10+")) techTags.Add("HDR10+");
            else if (raw.Contains("HDR")) techTags.Add("HDR");
            if (raw.Contains("HEVC") || raw.Contains("265")) techTags.Add("HEVC");
            else if (raw.Contains("264")) techTags.Add("H.264");
            if (raw.Contains("ATMOS")) techTags.Add("Atmos");
            else if (raw.Contains("EAC3") || raw.Contains("DDP") || raw.Contains("DD+")) techTags.Add("DD+ 5.1");
            else if (raw.Contains("5.1")) techTags.Add("5.1");
            techTags.Add(stream.IsDirectHttp ? "HTTP" : "Debrid");
            if (!stream.Compatibility.IsSafe) techTags.Add("⚠ Tizen");

            var cleanDesc = (stream.DisplayTitle ?? string.Empty).Replace("\r", " ").Replace("\n", " · ").Trim();
            var sub = techTags.Count > 0 && !string.IsNullOrWhiteSpace(cleanDesc)
                ? $"{string.Join(" · ", techTags)} — {cleanDesc}"
                : (!string.IsNullOrWhiteSpace(cleanDesc) ? cleanDesc : string.Join(" · ", techTags));
            if (sub.Length > 74) sub = sub[..74] + "...";

            var rightBadge = stream.Compatibility.IsSafe ? (qBadge ?? "OK") : "⚠";
            entries.Add(new PopoverEntry(
                Title: title,
                Subtitle: string.IsNullOrWhiteSpace(sub) ? null : sub,
                Badge: rightBadge,
                IsChecked: isActive,
                HasChevron: false,
                PrecededByDivider: false,
                OnSelect: () =>
                {
                    Close(notifyCaller: false);
                    SourceSelected?.Invoke(captured);
                }));
        }
    }

    private void RenderEntries(List<PopoverEntry> entries)
    {
        ClearItems();

        float y = 10f;
        int initialFocusIdx = 0;

        for (int i = 0; i < entries.Count; i++)
        {
            var e = entries[i];
            if (e.IsChecked) initialFocusIdx = i;

            if (e.PrecededByDivider && i > 0)
            {
                y += 6f;
                _listTrack.Add(new View
                {
                    Position = new Position(32, y),
                    Size = new Size(CardWidth - 64f, 1f),
                    BackgroundColor = new Color(1f, 1f, 1f, 0.16f)
                });
                y += 10f;
            }

            float h = string.IsNullOrWhiteSpace(e.Subtitle) ? 58f : 68f;
            var btn = CreateRowButton(e, y, h, i, entries.Count);
            _listTrack.Add(btn);
            _itemButtons.Add(btn);
            _itemTopY.Add(y);
            _itemHeight.Add(h);
            y += h + 6f;
        }

        float contentH = Math.Max(72f, y + 10f);
        float viewportH = Math.Min(MaxListHeight, contentH);
        float cardH = 62f + viewportH + 16f;

        _listTrack.SizeHeight = contentH;
        _listTrack.PositionY = 0f;
        _listViewport.SizeHeight = viewportH;
        _card.SizeHeight = cardH;
        _card.PositionY = Math.Max(48f, CardBottomY - cardH);

        // Strict Up/Down/Left/Right focus trapping inside popover
        for (int i = 0; i < _itemButtons.Count; i++)
        {
            var b = _itemButtons[i];
            b.UpFocusableView = i > 0 ? _itemButtons[i - 1] : b;
            b.DownFocusableView = i + 1 < _itemButtons.Count ? _itemButtons[i + 1] : b;
            b.LeftFocusableView = b;
            b.RightFocusableView = b;
        }

        Show();
        UiAnimationHelper.ScaleFadeIn(_card, 160);
        if (_itemButtons.Count > 0)
        {
            int focusIdx = Math.Clamp(initialFocusIdx, 0, _itemButtons.Count - 1);
            EnsureIndexVisible(focusIdx, viewportH);
            FocusManager.Instance.SetCurrentFocusView(_itemButtons[focusIdx]);
        }
    }

    private NuvioFocusableCard CreateRowButton(PopoverEntry e, float y, float h, int idx, int totalCount)
    {
        // Inset by 20px on both left and right so focusedScale (1.025x) NEVER clips the rounded oval ends!
        float w = CardWidth - 40f;
        var card = new NuvioFocusableCard(
            width: w,
            height: h,
            normalBackground: Color.Transparent,
            focusedBackground: Color.White,
            focusRingColor: Color.Transparent,
            cornerRadius: h / 2f,
            focusedScale: 1.025f,
            borderless: true)
        {
            Position = new Position(20f, y)
        };

        TextLabel? checkLbl = null;
        if (e.IsChecked)
        {
            checkLbl = new TextLabel
            {
                Position = new Position(18, 0),
                Size = new Size(28, h),
                Text = "✓",
                FontFamily = NuvioThemeTokens.PrimaryFontFamily,
                PixelSize = 23f,
                TextColor = Color.White,
                VerticalAlignment = VerticalAlignment.Center
            };
            NuvioUiComponents.ApplyFontWeight(checkLbl, "bold");
            card.Add(checkLbl);
        }

        float textX = 52f;
        float rightReserved = (e.HasChevron ? 38f : 16f) + (!string.IsNullOrWhiteSpace(e.Badge) ? 88f : 0f);
        float textW = Math.Max(140f, w - textX - rightReserved);

        var titleLbl = new TextLabel
        {
            Position = new Position(textX, string.IsNullOrWhiteSpace(e.Subtitle) ? 0f : 9f),
            Size = new Size(textW, string.IsNullOrWhiteSpace(e.Subtitle) ? h : 28f),
            Text = e.Title,
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 22f,
            TextColor = Color.White,
            VerticalAlignment = VerticalAlignment.Center,
            Ellipsis = true
        };
        NuvioUiComponents.ApplyFontWeight(titleLbl, "semibold");
        card.Add(titleLbl);

        TextLabel? subLbl = null;
        if (!string.IsNullOrWhiteSpace(e.Subtitle))
        {
            subLbl = new TextLabel
            {
                Position = new Position(textX, 37f),
                Size = new Size(textW, 24f),
                Text = e.Subtitle,
                FontFamily = NuvioThemeTokens.PrimaryFontFamily,
                PixelSize = 17f,
                TextColor = new Color(1f, 1f, 1f, 0.68f),
                VerticalAlignment = VerticalAlignment.Center,
                Ellipsis = true
            };
            card.Add(subLbl);
        }

        View? badgeBox = null;
        TextLabel? badgeLbl = null;
        if (!string.IsNullOrWhiteSpace(e.Badge))
        {
            float bw = e.Badge.Length >= 5 ? 74f : 52f;
            float bx = w - (e.HasChevron ? 44f : 20f) - bw;
            badgeBox = new View
            {
                Position = new Position(bx, (h - 26f) / 2f),
                Size = new Size(bw, 26f),
                BackgroundColor = Color.Transparent,
                CornerRadius = NuvioThemeTokens.UniformRadius(6f),
                CornerRadiusPolicy = VisualTransformPolicyType.Absolute,
                BorderlineWidth = 1.6f,
                BorderlineColor = new Color(1f, 1f, 1f, 0.85f)
            };
            badgeLbl = new TextLabel
            {
                Size = new Size(bw, 26f),
                Text = e.Badge,
                FontFamily = NuvioThemeTokens.PrimaryFontFamily,
                PixelSize = 13f,
                TextColor = Color.White,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
            NuvioUiComponents.ApplyFontWeight(badgeLbl, "bold");
            badgeBox.Add(badgeLbl);
            card.Add(badgeBox);
        }

        ImageView? chevron = null;
        if (e.HasChevron)
        {
            chevron = NuvioUiComponents.CreateMonochromeIcon(
                "ic_nuvio_chevron_right.svg",
                w - 34f, (h - 18f) / 2f, 18f,
                new Color(1f, 1f, 1f, 0.72f));
            card.Add(chevron);
        }

        card.FocusGained += (_, _) =>
        {
            titleLbl.TextColor = Color.Black;
            if (checkLbl is not null) checkLbl.TextColor = Color.Black;
            if (subLbl is not null) subLbl.TextColor = NuvioThemeTokens.FromHex("#3A3A3C");
            if (badgeBox is not null) badgeBox.BorderlineColor = Color.Black;
            if (badgeLbl is not null) badgeLbl.TextColor = Color.Black;
            if (chevron is not null) chevron.Color = Color.Black;
            EnsureIndexVisible(idx, _listViewport.SizeHeight);
            InteractionTouched?.Invoke();
        };
        card.FocusLost += (_, _) =>
        {
            titleLbl.TextColor = Color.White;
            if (checkLbl is not null) checkLbl.TextColor = Color.White;
            if (subLbl is not null) subLbl.TextColor = new Color(1f, 1f, 1f, 0.68f);
            if (badgeBox is not null) badgeBox.BorderlineColor = new Color(1f, 1f, 1f, 0.85f);
            if (badgeLbl is not null) badgeLbl.TextColor = Color.White;
            if (chevron is not null) chevron.Color = new Color(1f, 1f, 1f, 0.72f);
        };
        card.Activated += (_, _) =>
        {
            InteractionTouched?.Invoke();
            e.OnSelect();
        };
        card.KeyEvent += (_, args) =>
        {
            if (args.Key.State != Key.StateType.Down) return false;
            var k = args.Key.KeyPressedName;
            if (k is "Left" or "Right") return true;
            if (idx == 0 && k == "Up") return true;
            if (idx == totalCount - 1 && k == "Down") return true;
            return false;
        };

        return card;
    }

    private void EnsureIndexVisible(int idx, float viewportH)
    {
        if (idx < 0 || idx >= _itemTopY.Count) return;
        float contentH = _listTrack.SizeHeight;
        if (contentH <= viewportH + 1f)
        {
            _listTrack.PositionY = 0f;
            return;
        }

        float top = _itemTopY[idx];
        float bottom = top + _itemHeight[idx];
        float curOffset = -_listTrack.PositionY;
        float nextOffset = curOffset;

        if (top < curOffset + 12f) nextOffset = Math.Max(0f, top - 12f);
        else if (bottom > curOffset + viewportH - 12f) nextOffset = Math.Min(contentH - viewportH, bottom - viewportH + 12f);

        if (Math.Abs(nextOffset - curOffset) < 1f) return;

        try
        {
            _scrollAnim?.Stop();
            _scrollAnim?.Dispose();
            var anim = new Animation(140) { DefaultAlphaFunction = new AlphaFunction(AlphaFunction.BuiltinFunctions.EaseOutSine) };
            anim.AnimateTo(_listTrack, "PositionY", -nextOffset);
            _scrollAnim = anim;
            anim.Finished += (_, _) =>
            {
                if (ReferenceEquals(_scrollAnim, anim)) _scrollAnim = null;
                try { anim.Dispose(); } catch { }
            };
            anim.Play();
        }
        catch
        {
            _listTrack.PositionY = -nextOffset;
        }
    }

    private void ClearItems()
    {
        _itemButtons.Clear();
        _itemTopY.Clear();
        _itemHeight.Clear();
        while (_listTrack.ChildCount > 0)
        {
            var c = _listTrack.GetChildAt(0);
            _listTrack.Remove(c);
            c.Dispose();
        }
    }

    private static int LanguageSortOrder(string? lang)
    {
        var norm = TrackLanguageHelper.NormalizeCode(lang);
        return norm switch
        {
            "pt-br" or "pt" => 0,
            "en" => 1,
            "es" => 2,
            "ja" => 3,
            "ko" => 4,
            "fr" => 5,
            "de" => 6,
            "it" => 7,
            _ => 20
        };
    }

    private static string DescribeStylePreset(SubtitleStyleConfig style)
    {
        if (style.ColorHex.Equals("#FFD60A", StringComparison.OrdinalIgnoreCase)) return "Amarelo cinema";
        return style.BackgroundAlpha > 0.15f ? "Fundo escuro" : "Fundo transparente";
    }

    private static string? ExtractQualityBadge(string text)
    {
        var u = (text ?? string.Empty).ToUpperInvariant();
        if (u.Contains("2160") || u.Contains("4K") || u.Contains("UHD")) return "4K";
        if (u.Contains("1080")) return "1080p";
        if (u.Contains("720")) return "720p";
        return null;
    }
}
