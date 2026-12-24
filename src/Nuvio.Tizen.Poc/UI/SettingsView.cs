using Nuvio.Tizen.Core.Localization;
using Nuvio.Tizen.Core.Models;
using Nuvio.Tizen.Core.Server;
using Nuvio.Tizen.Core.Subtitles;
using Nuvio.Tizen.Poc.Theme;
using Nuvio.Tizen.Poc.UI.Player;
using Tizen.NUI;
using Tizen.NUI.BaseComponents;

namespace Nuvio.Tizen.Poc.UI;

/// <summary>
/// Nuvio TV (tvOS 18) Settings ("Ajustes") screen matching reference photos:
/// - Matte slate-lavender background (#54566B -> #404254)
/// - Large minimalist outline icon on the left (globe / sliders / user / gear)
/// - Rounded pill rows on the right turning crisp white on focus with value + ">" chevron
/// - Dedicated Nuvio TV sub-picker screen (e.g. Idioma de áudio, Legendas, Tema) with checkmark "✓"
/// </summary>
public sealed class SettingsView : View
{
    private sealed record PickerChoice(string Title, string Subtitle, string Value);

    private readonly View _mainContainer;
    private readonly ImageView _leftIcon;
    private readonly TextLabel _statusToast;
    private readonly NuvioVerticalList _list;
    private readonly List<NuvioFocusableCard> _cards = new();
    private readonly List<string> _cardKeys = new();
    private readonly List<int> _cardListEntryIndices = new();
    private string _focusedRowKey = string.Empty;

    // Sub-picker screen (Photo 6: "Idioma" with large globe on left + white pill list with ✓)
    private readonly View _subPickerContainer;
    private readonly ImageView _subPickerIcon;
    private readonly TextLabel _subPickerTitle;
    private readonly NuvioVerticalList _subPickerList;
    private readonly List<NuvioFocusableCard> _subPickerCards = new();

    private View? _topReturnTarget;
    private AppUserSettings _settings = new();
    private TraktAuthSession? _traktSession;
    private SimklAuthSession? _simklSession;
    private bool _traktConfigured;
    private bool _simklConfigured;
    private bool _animeSkipEnvClientConfigured;
    private LanServerStateSnapshot? _lanServerState;
    private DebridKeys _debridKeys = new();
    private bool _premiumizeAuthConfigured;
    private IReadOnlyList<(string Key, string Title, string Source)> _availableCatalogs = Array.Empty<(string, string, string)>();
    private bool _inSubPicker;
    private int _returnRowIndex;

    public event Action<AppUserSettings>? SettingsChanged;
    public event Action? ClearCacheRequested;
    public event Action? OpenAccountRequested;
    public event Action? OpenAddonsRequested;
    public event Action? OpenDiagnosticsRequested;
    public event Action? PreviewAmbientModeRequested;
    public event Action? TraktConnectRequested;
    public event Action? TraktSyncRequested;
    public event Action? TraktDisconnectRequested;
    public event Action? SimklConnectRequested;
    public event Action? SimklSyncRequested;
    public event Action? SimklDisconnectRequested;
    public event Action<string>? DebridConnectRequested;
    public event Action<string>? DebridDisconnectRequested;

    public SettingsView()
    {
        Size = new Size(NuvioThemeTokens.ViewportWidth, NuvioThemeTokens.ViewportHeight);
        Position = new Position(0, 0);
        // Mesmo fundo cinza-ardósia unificado do restante da TV (zero faixa cinza embaixo)
        NuvioUiComponents.ApplyAppPageBackground(this);
        ClippingMode = ClippingModeType.ClipToBoundingBox;

        // ── Main 2-column Settings View ──
        _mainContainer = new View
        {
            Position = new Position(0, 0),
            Size = new Size(NuvioThemeTokens.ViewportWidth, NuvioThemeTokens.ViewportHeight),
            BackgroundColor = Color.Transparent
        };
        Add(_mainContainer);

        _leftIcon = new ImageView
        {
            Position = new Position(195, 250),
            Size = new Size(400, 400),
            FittingMode = FittingModeType.ShrinkToFit
        };
        _mainContainer.Add(_leftIcon);

        _statusToast = new TextLabel
        {
            Position = new Position(115, 686),
            Size = new Size(560, 44),
            Text = string.Empty,
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 21f,
            TextColor = new Color(1f, 1f, 1f, 0.78f),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Ellipsis = true
        };
        NuvioUiComponents.ApplyFontWeight(_statusToast, "bold");
        _mainContainer.Add(_statusToast);

        // Lista estendida até a borda inferior (Y=84..1080) sem faixa cinza embaixo; espaçamento compacto como na foto
        _list = new NuvioVerticalList(940f, 996f, gap: 4f)
        {
            Position = new Position(836, 84),
            DefaultTopPadding = 14f,
            FirstRowTopPadding = 0f
        };
        _mainContainer.Add(_list);

        // ── Sub-Picker Screen (Seleção de Idioma / Opções) ──
        _subPickerContainer = new View
        {
            Position = new Position(0, 0),
            Size = new Size(NuvioThemeTokens.ViewportWidth, NuvioThemeTokens.ViewportHeight),
            BackgroundColor = Color.Transparent
        };

        _subPickerTitle = new TextLabel
        {
            Position = new Position(120, 68),
            Size = new Size(1680, 58),
            Text = string.Empty,
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 46f,
            TextColor = Color.White,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        NuvioUiComponents.ApplyFontWeight(_subPickerTitle, "extraBold");
        _subPickerContainer.Add(_subPickerTitle);

        _subPickerIcon = new ImageView
        {
            Position = new Position(195, 280),
            Size = new Size(400, 400),
            FittingMode = FittingModeType.ShrinkToFit
        };
        _subPickerContainer.Add(_subPickerIcon);

        _subPickerList = new NuvioVerticalList(940f, 920f, gap: 4f)
        {
            Position = new Position(836, 160),
            DefaultTopPadding = 14f,
            FirstRowTopPadding = 0f
        };
        _subPickerContainer.Add(_subPickerList);

        _subPickerContainer.Hide();
        Add(_subPickerContainer);

        SetLeftIcon("globe");
    }

    public bool IsSubPickerOpen => _inSubPicker;

    public bool HandleBackKey()
    {
        if (!_inSubPicker) return false;
        CloseSubPicker();
        return true;
    }

    public View? GetPrimaryFocusView() =>
        _inSubPicker
            ? (_subPickerCards.Count > 0 ? _subPickerCards[0] : null)
            : (_cards.Count > 0 ? _cards[0] : null);

    public View? GetResumeFocusView()
    {
        if (_inSubPicker)
        {
            return _subPickerCards.Count > 0 ? _subPickerCards[0] : null;
        }
        int idx = ResolveSavedCardIndex();
        return idx >= 0 && idx < _cards.Count ? _cards[idx] : GetPrimaryFocusView();
    }

    private int ResolveSavedCardIndex()
    {
        if (!string.IsNullOrEmpty(_focusedRowKey))
        {
            int byKey = _cardKeys.FindIndex(k => string.Equals(k, _focusedRowKey, StringComparison.Ordinal));
            if (byKey >= 0) return byKey;
        }
        return _cards.Count > 0 ? Math.Clamp(_returnRowIndex, 0, _cards.Count - 1) : -1;
    }

    private void RestoreFocusToSavedRow()
    {
        int idx = ResolveSavedCardIndex();
        if (idx < 0 || idx >= _cards.Count) return;
        _returnRowIndex = idx;
        if (idx < _cardListEntryIndices.Count)
        {
            _list.ScrollToIndex(_cardListEntryIndices[idx], animate: false);
        }
        var target = _cards[idx];
        FocusManager.Instance.SetCurrentFocusView(target);
        UiThreadDispatcher.Post(() =>
        {
            if (!_inSubPicker && Visibility && idx < _cards.Count && ReferenceEquals(_cards[idx], target))
            {
                if (idx < _cardListEntryIndices.Count)
                {
                    _list.ScrollToIndex(_cardListEntryIndices[idx], animate: false);
                }
                FocusManager.Instance.SetCurrentFocusView(target);
            }
        });
    }

    public void BindTopExitView(View? topNav)
    {
        _topReturnTarget = topNav;
        if (_cards.Count > 0)
        {
            _cards[0].UpFocusableView = topNav;
        }
        foreach (var card in _cards)
        {
            card.LeftFocusableView = null;
        }
    }

    public void SetStatus(string message) => _statusToast.Text = message;

    public void BindState(
        AppUserSettings settings,
        TraktAuthSession? traktSession = null,
        SimklAuthSession? simklSession = null,
        bool traktConfigured = false,
        bool simklConfigured = false,
        bool animeSkipEnvClientConfigured = false,
        IReadOnlyList<(string Key, string Title, string Source)>? availableCatalogs = null,
        bool keepFocusIndex = false,
        LanServerStateSnapshot? lanServerState = null,
        DebridKeys? debridKeys = null,
        bool premiumizeAuthConfigured = false)
    {
        _settings = settings;
        _traktSession = traktSession;
        _simklSession = simklSession;
        _traktConfigured = traktConfigured;
        _simklConfigured = simklConfigured;
        _animeSkipEnvClientConfigured = animeSkipEnvClientConfigured;
        if (lanServerState is not null) _lanServerState = lanServerState;
        if (debridKeys is not null) _debridKeys = debridKeys;
        _premiumizeAuthConfigured = premiumizeAuthConfigured;
        if (availableCatalogs is not null) _availableCatalogs = availableCatalogs;
        if (_inSubPicker)
        {
            _inSubPicker = false;
            _subPickerContainer.Hide();
            _mainContainer.Show();
        }
        RebuildRows(keepFocusIndex: keepFocusIndex);
    }

    private void RebuildRows(bool keepFocusIndex)
    {
        if (keepFocusIndex)
        {
            var curFocused = FocusManager.Instance.GetCurrentFocusView() as NuvioFocusableCard;
            int liveIdx = curFocused is not null ? _cards.IndexOf(curFocused) : -1;
            if (liveIdx >= 0 && liveIdx < _cardKeys.Count)
            {
                _returnRowIndex = liveIdx;
                _focusedRowKey = _cardKeys[liveIdx];
            }
        }
        else
        {
            _returnRowIndex = 0;
            _focusedRowKey = string.Empty;
        }
        _list.ClearEntries();
        _cards.Clear();
        _cardKeys.Clear();
        _cardListEntryIndices.Clear();

        // Top standalone pill: Perfis (exact Nuvio TV Ajustes photo!)
        AddPillRow(L.T("settings.profiles_account"), string.Empty, "user", showChevron: true, () => OpenAccountRequested?.Invoke());

        AddSectionLabel(L.T("settings.section_general"));
        AddPillRow(L.T("settings.app_language"), L.GetLanguageNativeName(_settings.AppLanguage), "globe", showChevron: true, () =>
        {
            OpenSubPicker(
                L.T("settings.app_language"),
                "globe",
                L.NormalizeLanguageCode(_settings.AppLanguage),
                L.SupportedLanguages
                    .Select(lang => new PickerChoice(lang.NativeName, lang.EnglishName, lang.Code))
                    .ToArray(),
                val =>
                {
                    L.SetLanguage(val);
                    UpdateSettings(_settings with { AppLanguage = val });
                    SetStatus(L.F("settings.app_language_restart_hint", L.GetLanguageNativeName(val)));
                });
        });
        AddPillRow(L.T("settings.addons_sources"), string.Empty, "puzzle", showChevron: true, () => OpenAddonsRequested?.Invoke());
        AddPillRow(L.T("settings.audio_language"), FormatAudioLang(_settings.PreferredAudioLanguage), "globe", showChevron: true, () =>
        {
            var audioChoices = new List<PickerChoice>
            {
                new(L.T("settings.lang_original"), string.Empty, MediaLanguageCatalog.AudioOriginal),
                new("Padrão da mídia", string.Empty, MediaLanguageCatalog.AudioDefault),
                new("Idioma do sistema", string.Empty, MediaLanguageCatalog.AudioDevice)
            };
            foreach (var lang in MediaLanguageCatalog.AllLanguages)
            {
                audioChoices.Add(new PickerChoice(lang.DisplayName, string.Empty, lang.Code));
            }
            var curAudio = MediaLanguageCatalog.NormalizeStoredCode(_settings.PreferredAudioLanguage, isAudio: true);
            OpenSubPicker(
                L.T("settings.audio_language"),
                "globe",
                curAudio,
                audioChoices,
                val => UpdateSettings(_settings with { PreferredAudioLanguage = val }));
        });
        AddPillRow(L.T("settings.auto_subtitles"), FormatSubtitleLang(_settings.PreferredSubtitleLanguage), "globe", showChevron: true, () =>
        {
            var subChoices = new List<PickerChoice>
            {
                new(L.T("common.disabled"), string.Empty, MediaLanguageCatalog.SubtitleOff),
                new("Idioma do sistema", string.Empty, MediaLanguageCatalog.SubtitleDevice)
            };
            foreach (var lang in MediaLanguageCatalog.AllLanguages)
            {
                subChoices.Add(new PickerChoice(lang.DisplayName, string.Empty, lang.Code));
            }
            var curSub = string.Equals(_settings.PreferredSubtitleLanguage, MediaLanguageCatalog.SubtitleOff, StringComparison.OrdinalIgnoreCase)
                ? MediaLanguageCatalog.SubtitleOff
                : MediaLanguageCatalog.NormalizeStoredCode(_settings.PreferredSubtitleLanguage, isAudio: false);
            OpenSubPicker(
                L.T("settings.auto_subtitles"),
                "globe",
                curSub,
                subChoices,
                val => UpdateSettings(_settings with { PreferredSubtitleLanguage = val }));
        });
        AddPillRow(L.T("settings.tmdb_ptbr"), _settings.EnrichMetadataWithTmdbPtBr ? L.T("common.enabled") : L.T("common.disabled"), "globe", showChevron: false, () =>
            UpdateSettings(_settings with { EnrichMetadataWithTmdbPtBr = !_settings.EnrichMetadataWithTmdbPtBr }));

        AddSectionLabel(L.T("settings.section_subtitles"));
        AddPillRow(L.T("settings.sub_size"), $"{_settings.SubtitleFontSize} px", "sliders", showChevron: true, () =>
        {
            OpenSubPicker(
                L.T("settings.sub_size"),
                "sliders",
                _settings.SubtitleFontSize.ToString(),
                new[]
                {
                    new PickerChoice("Pequeno / Small", "30 px", "30"),
                    new PickerChoice("Médio / Medium", "36 px", "36"),
                    new PickerChoice("Grande / Large", "44 px", "44"),
                    new PickerChoice("Extra Grande / XL", "52 px", "52")
                },
                val => { if (int.TryParse(val, out int sz)) UpdateSettings(_settings with { SubtitleFontSize = sz }); });
        });
        AddPillRow(L.T("settings.sub_color"), FormatSubColor(_settings.SubtitleColorHex), "sliders", showChevron: true, () =>
        {
            OpenSubPicker(
                L.T("settings.sub_color"),
                "sliders",
                _settings.SubtitleColorHex,
                new[]
                {
                    new PickerChoice("Branco / White", "Nuvio TV", "#FFFFFF"),
                    new PickerChoice("Amarelo / Yellow", "Cinema", "#FFFF00"),
                    new PickerChoice("Azul Claro / Sky", "Night", "#38BDF8")
                },
                val => UpdateSettings(_settings with { SubtitleColorHex = val }));
        });
        AddPillRow(L.T("settings.sub_bg"), _settings.SubtitleBackgroundAlpha >= 0.7f ? "72%" : (_settings.SubtitleBackgroundAlpha >= 0.4f ? "48%" : "0%"), "sliders", showChevron: false, () =>
        {
            float next = _settings.SubtitleBackgroundAlpha >= 0.7f ? 0.48f : (_settings.SubtitleBackgroundAlpha >= 0.4f ? 0f : 0.72f);
            UpdateSettings(_settings with { SubtitleBackgroundAlpha = next });
        });
        AddPillRow(L.T("settings.sub_bold"), _settings.SubtitleBold ? L.T("common.enabled") : L.T("common.disabled"), "sliders", showChevron: false, () =>
            UpdateSettings(_settings with { SubtitleBold = !_settings.SubtitleBold }));
        AddPillRow(L.T("settings.sub_outline"), _settings.SubtitleOutlineEnabled ? L.T("common.enabled") : L.T("common.disabled"), "sliders", showChevron: false, () =>
            UpdateSettings(_settings with { SubtitleOutlineEnabled = !_settings.SubtitleOutlineEnabled }));
        AddPillRow(L.T("settings.sub_offset"), $"{_settings.SubtitleBottomOffset}%", "sliders", showChevron: true, () =>
        {
            OpenSubPicker(
                L.T("settings.sub_offset"),
                "sliders",
                _settings.SubtitleBottomOffset.ToString(),
                new[]
                {
                    new PickerChoice("5%", "Bottom", "5"),
                    new PickerChoice("10%", "Medium", "10"),
                    new PickerChoice("16%", "High", "16")
                },
                val => { if (int.TryParse(val, out int off)) UpdateSettings(_settings with { SubtitleBottomOffset = off }); });
        });
        AddPillRow(L.T("settings.sub_sdh_filter"), _settings.SubtitleSdhFilter ? L.T("common.enabled") : L.T("common.disabled"), "sliders", showChevron: false, () =>
            UpdateSettings(_settings with { SubtitleSdhFilter = !_settings.SubtitleSdhFilter }));
        AddPillRow(L.T("settings.sub_auto_sync"), _settings.SubtitleAutoSyncEnabled ? L.T("common.enabled") : L.T("common.disabled"), "sliders", showChevron: false, () =>
            UpdateSettings(_settings with { SubtitleAutoSyncEnabled = !_settings.SubtitleAutoSyncEnabled }));

        AddSectionLabel(L.T("settings.section_tracking"));
        string traktValue = _traktSession?.IsAuthenticated == true
            ? $"@{_traktSession.Username}"
            : (_traktConfigured ? "Conectar" : "Sem credenciais");
        AddPillRow("Trakt", traktValue, "user", showChevron: true, () =>
        {
            if (_traktSession?.IsAuthenticated == true)
            {
                OpenSubPicker(
                    $"Trakt (@{_traktSession.Username})",
                    "user",
                    _settings.TraktScrobbleEnabled ? "scrobble_on" : "scrobble_off",
                    new[]
                    {
                        new PickerChoice("Sincronizar agora", "Puxar assistidos e watchlist do Trakt", "sync"),
                        new PickerChoice(_settings.TraktScrobbleEnabled ? "Scrobble automático: Ativado" : "Scrobble automático: Desativado", "Enviar início, pausa e conclusão do player", "toggle_scrobble"),
                        new PickerChoice("Desconectar Trakt", "Revogar token e sair da conta Trakt", "disconnect")
                    },
                    val =>
                    {
                        if (val == "sync") TraktSyncRequested?.Invoke();
                        else if (val == "toggle_scrobble") UpdateSettings(_settings with { TraktScrobbleEnabled = !_settings.TraktScrobbleEnabled });
                        else if (val == "disconnect") TraktDisconnectRequested?.Invoke();
                    });
            }
            else
            {
                TraktConnectRequested?.Invoke();
            }
        });

        string simklValue = _simklSession?.IsAuthenticated == true
            ? $"@{_simklSession.Username}"
            : (_simklConfigured ? "Conectar" : "Sem credenciais");
        AddPillRow("Simkl", simklValue, "user", showChevron: true, () =>
        {
            if (_simklSession?.IsAuthenticated == true)
            {
                OpenSubPicker(
                    $"Simkl (@{_simklSession.Username})",
                    "user",
                    _settings.SimklScrobbleEnabled ? "scrobble_on" : "scrobble_off",
                    new[]
                    {
                        new PickerChoice("Sincronizar agora", "Puxar assistidos e lista do Simkl", "sync"),
                        new PickerChoice(_settings.SimklScrobbleEnabled ? "Scrobble automático: Ativado" : "Scrobble automático: Desativado", "Enviar início, pausa e conclusão do player", "toggle_scrobble"),
                        new PickerChoice("Desconectar Simkl", "Remover token salvo do Simkl", "disconnect")
                    },
                    val =>
                    {
                        if (val == "sync") SimklSyncRequested?.Invoke();
                        else if (val == "toggle_scrobble") UpdateSettings(_settings with { SimklScrobbleEnabled = !_settings.SimklScrobbleEnabled });
                        else if (val == "disconnect") SimklDisconnectRequested?.Invoke();
                    });
            }
            else
            {
                SimklConnectRequested?.Invoke();
            }
        });

        AddSectionLabel(L.T("settings.section_skip"));
        AddPillRow(L.T("settings.animeskip"), _settings.AnimeSkipEnabled ? L.T("common.enabled") : L.T("common.disabled"), "sliders", showChevron: false, () =>
            UpdateSettings(_settings with { AnimeSkipEnabled = !_settings.AnimeSkipEnabled }));
        AddPillRow(L.T("settings.auto_skip_intro"), _settings.AnimeSkipAutoSkipIntro ? L.T("common.enabled") : L.T("common.disabled"), "sliders", showChevron: false, () =>
            UpdateSettings(_settings with { AnimeSkipAutoSkipIntro = !_settings.AnimeSkipAutoSkipIntro }));
        bool hasAnimeSkipId = !string.IsNullOrWhiteSpace(_settings.AnimeSkipClientId) || _animeSkipEnvClientConfigured;
        AddPillRow(L.T("settings.skip_providers"), hasAnimeSkipId ? "IntroDB + AniSkip + Anime-Skip" : "IntroDB + AniSkip", "sliders", showChevron: false, () =>
            SetStatus(hasAnimeSkipId ? "Anime-Skip Client ID active." : "Set NuvioAnimeSkipClientId in local.tizen.props for Anime-Skip."));

        AddSectionLabel(L.T("settings.section_playback"));
        AddPillRow(L.T("settings.auto_play"), _settings.AutoPlayBestSource ? L.T("common.enabled") : L.T("common.disabled"), "sliders", showChevron: false, () =>
            UpdateSettings(_settings with { AutoPlayBestSource = !_settings.AutoPlayBestSource }));
        AddPillRow(L.T("settings.auto_next"), _settings.AutoNextEpisode ? L.T("common.enabled") : L.T("common.disabled"), "sliders", showChevron: false, () =>
            UpdateSettings(_settings with { AutoNextEpisode = !_settings.AutoNextEpisode }));
        string swLabel = !_settings.StillWatchingEnabled ? L.T("common.disabled") : $"{_settings.StillWatchingThreshold} eps";
        AddPillRow(L.T("settings.still_watching"), swLabel, "sliders", showChevron: true, () =>
        {
            OpenSubPicker(
                L.T("settings.still_watching"),
                "sliders",
                _settings.StillWatchingEnabled ? _settings.StillWatchingThreshold.ToString() : "0",
                new[]
                {
                    new PickerChoice(L.T("common.disabled"), "Off", "0"),
                    new PickerChoice("2 eps", "2", "2"),
                    new PickerChoice("3 eps", "3", "3"),
                    new PickerChoice("5 eps", "5", "5")
                },
                val =>
                {
                    if (val == "0") UpdateSettings(_settings with { StillWatchingEnabled = false });
                    else if (int.TryParse(val, out int n)) UpdateSettings(_settings with { StillWatchingEnabled = true, StillWatchingThreshold = n });
                });
        });
        AddPillRow(L.T("settings.proxy_mode"), _settings.ForceLocalProxy ? "Proxy" : "Direct HW", "sliders", showChevron: false, () =>
            UpdateSettings(_settings with { ForceLocalProxy = !_settings.ForceLocalProxy }));
        AddPillRow(L.T("settings.hide_unsafe"), _settings.HideUnsafeTizenStreams ? L.T("common.enabled") : L.T("common.disabled"), "sliders", showChevron: false, () =>
            UpdateSettings(_settings with { HideUnsafeTizenStreams = !_settings.HideUnsafeTizenStreams }));

        AddSectionLabel(L.T("settings.section_ambient"));
        AddPillRow(L.T("settings.ambient_enabled"), _settings.AmbientModeEnabled ? L.T("common.enabled") : L.T("common.disabled"), "globe", showChevron: false, () =>
            UpdateSettings(_settings with { AmbientModeEnabled = !_settings.AmbientModeEnabled }));
        if (_settings.AmbientModeEnabled)
        {
            AddPillRow(L.T("settings.ambient_timeout"), L.F("settings.ambient_timeout_min", _settings.AmbientModeTimeoutMinutes), "sliders", showChevron: true, () =>
            {
                OpenSubPicker(
                    L.T("settings.ambient_timeout"),
                    "sliders",
                    _settings.AmbientModeTimeoutMinutes.ToString(),
                    AmbientModeConstants.TimeoutOptionsMinutes
                        .Select(m => new PickerChoice(L.F("settings.ambient_timeout_min", m), L.T("settings.ambient_enabled"), m.ToString()))
                        .ToArray(),
                    val => { if (int.TryParse(val, out int m)) UpdateSettings(_settings with { AmbientModeTimeoutMinutes = m }); });
            });

            var validSelected = _settings.AmbientModeCatalogKeys
                .Where(k => _availableCatalogs.Any(c => string.Equals(c.Key, k, StringComparison.OrdinalIgnoreCase)))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Take(AmbientModeConstants.MaxCatalogs)
                .ToList();
            string catValue = validSelected.Count == 0
                ? L.T("settings.ambient_catalogs_default")
                : L.F("settings.ambient_catalogs_count", validSelected.Count, AmbientModeConstants.MaxCatalogs);
            AddPillRow(L.T("settings.ambient_catalogs"), catValue, "puzzle", showChevron: true, () =>
            {
                if (_availableCatalogs.Count == 0)
                {
                    SetStatus(L.T("settings.ambient_catalogs_default"));
                    return;
                }
                OpenAmbientCatalogMultiPicker(validSelected);
            });

            AddPillRow(L.T("settings.ambient_preview"), string.Empty, "globe", showChevron: true, () =>
                PreviewAmbientModeRequested?.Invoke());
        }

        AddSectionLabel("DEBRID");
        AddPillRow("Debrid direto", _settings.DebridEnabled ? L.T("common.enabled") : L.T("common.disabled"), "puzzle", showChevron: false, () =>
            UpdateSettings(_settings with { DebridEnabled = !_settings.DebridEnabled }));

        AddPillRow("Provedor preferido", FormatDebridProvider(_settings.PreferredDebridProvider), "puzzle", showChevron: true, () =>
        {
            OpenSubPicker(
                "Provedor Debrid",
                "puzzle",
                _settings.PreferredDebridProvider,
                new[]
                {
                    new PickerChoice("Automático", string.Empty, "auto"),
                    new PickerChoice("TorBox", string.Empty, "torbox"),
                    new PickerChoice("Real-Debrid", string.Empty, "realdebrid"),
                    new PickerChoice("Premiumize", string.Empty, "premiumize")
                },
                val => UpdateSettings(_settings with { PreferredDebridProvider = val }));
        });

        AddPillRow("Pré-resolução instantânea", _settings.DebridPreResolveLimit <= 0 ? L.T("common.disabled") : $"{_settings.DebridPreResolveLimit} fontes", "sliders", showChevron: true, () =>
        {
            OpenSubPicker(
                "Pré-resolução instantânea",
                "sliders",
                _settings.DebridPreResolveLimit.ToString(),
                new[]
                {
                    new PickerChoice(L.T("common.disabled"), string.Empty, "0"),
                    new PickerChoice("2 fontes", string.Empty, "2"),
                    new PickerChoice("3 fontes", string.Empty, "3"),
                    new PickerChoice("5 fontes", string.Empty, "5")
                },
                val => { if (int.TryParse(val, out int lim)) UpdateSettings(_settings with { DebridPreResolveLimit = lim }); });
        });

        bool hasTb = !string.IsNullOrWhiteSpace(_debridKeys.TorboxApiKey);
        AddPillRow("TorBox", hasTb ? "Conectado (Desconectar)" : "Conectar via QR", "puzzle", showChevron: true, () =>
        {
            if (hasTb) DebridDisconnectRequested?.Invoke("torbox");
            else DebridConnectRequested?.Invoke("torbox");
        });

        bool hasPm = !string.IsNullOrWhiteSpace(_debridKeys.PremiumizeApiKey);
        AddPillRow("Premiumize", hasPm ? "Conectado (Desconectar)" : (_premiumizeAuthConfigured ? "Conectar via QR" : "Via conta Nuvio"), "puzzle", showChevron: true, () =>
        {
            if (hasPm) DebridDisconnectRequested?.Invoke("premiumize");
            else DebridConnectRequested?.Invoke("premiumize");
        });

        bool hasRd = !string.IsNullOrWhiteSpace(_debridKeys.RealDebridApiKey);
        AddPillRow("Real-Debrid", hasRd ? "Conectado (Desconectar)" : "Via conta Nuvio", "puzzle", showChevron: hasRd, () =>
        {
            if (hasRd) DebridDisconnectRequested?.Invoke("realdebrid");
            else SetStatus("Real-Debrid sincroniza automaticamente pela Conta Nuvio.");
        });

        AddSectionLabel(L.T("settings.section_system"));
        AddPillRow(L.T("settings.clear_cache"), string.Empty, "gear", showChevron: true, () => ClearCacheRequested?.Invoke());
        var lanBadge = _lanServerState is { IsRunning: true }
            ? $"PIN {_lanServerState.FormattedPin}"
            : L.T("common.disabled");
        AddPillRow(L.T("settings.diagnostics"), lanBadge, "gear", showChevron: true, () => OpenDiagnosticsRequested?.Invoke());

        for (int i = 0; i < _cards.Count; i++)
        {
            _cards[i].LeftFocusableView = null;
            _cards[i].UpFocusableView = i > 0 ? _cards[i - 1] : _topReturnTarget;
            _cards[i].DownFocusableView = i + 1 < _cards.Count ? _cards[i + 1] : _cards[i];
        }

        if (keepFocusIndex)
        {
            RestoreFocusToSavedRow();
        }
    }

    private void OpenSubPicker(string title, string iconKey, string currentValue, IReadOnlyList<PickerChoice> choices, Action<string> onSelect)
    {
        var curFocused = FocusManager.Instance.GetCurrentFocusView() as NuvioFocusableCard;
        int curIdx = curFocused is not null ? _cards.IndexOf(curFocused) : -1;
        if (curIdx >= 0 && curIdx < _cardKeys.Count)
        {
            _returnRowIndex = curIdx;
            _focusedRowKey = _cardKeys[curIdx];
        }
        _inSubPicker = true;
        _subPickerTitle.Text = title;
        _subPickerIcon.ResourceUrl = EnsureOutlineIconSvg(iconKey);
        _subPickerList.ClearEntries();
        _subPickerCards.Clear();

        int selectedIdx = 0;
        for (int i = 0; i < choices.Count; i++)
        {
            var choice = choices[i];
            bool isSelected = string.Equals(choice.Value, currentValue, StringComparison.OrdinalIgnoreCase);
            if (isSelected) selectedIdx = i;
            bool isSingleLinePill = string.IsNullOrWhiteSpace(choice.Subtitle);

            float cardH = isSingleLinePill ? 60f : 78f;
            float holderH = isSingleLinePill ? 66f : 86f;
            float radius = isSingleLinePill ? 30f : 20f;

            var holder = new View
            {
                Size = new Size(940, holderH),
                BackgroundColor = Color.Transparent
            };
            var card = new NuvioFocusableCard(
                width: 800f, height: cardH,
                normalBackground: NuvioUiComponents.SettingsPillNormalBg,
                focusedBackground: Color.White,
                focusRingColor: Color.Transparent,
                cornerRadius: radius, focusedScale: 1.03f, borderless: true, enableDepthShadow: false)
            {
                Position = new Position(48, (holderH - cardH) / 2f)
            };
            holder.Add(card);

            var titleLbl = new TextLabel
            {
                Position = new Position(28, isSingleLinePill ? 0f : 11f),
                Size = new Size(668, isSingleLinePill ? cardH : 34f),
                Text = choice.Title,
                FontFamily = NuvioThemeTokens.PrimaryFontFamily,
                PixelSize = isSingleLinePill ? 24f : 27f,
                TextColor = Color.White,
                VerticalAlignment = VerticalAlignment.Center,
                Ellipsis = true
            };
            NuvioUiComponents.ApplyFontWeight(titleLbl, "extraBold");
            card.Add(titleLbl);

            TextLabel? subLbl = null;
            if (!isSingleLinePill)
            {
                subLbl = new TextLabel
                {
                    Position = new Position(28, 44),
                    Size = new Size(668, 26),
                    Text = choice.Subtitle,
                    FontFamily = NuvioThemeTokens.PrimaryFontFamily,
                    PixelSize = 19f,
                    TextColor = new Color(1f, 1f, 1f, 0.78f),
                    VerticalAlignment = VerticalAlignment.Center,
                    Ellipsis = true
                };
                NuvioUiComponents.ApplyFontWeight(subLbl, "bold");
                card.Add(subLbl);
            }

            TextLabel? checkLbl = null;
            if (isSelected)
            {
                checkLbl = new TextLabel
                {
                    Position = new Position(728, 0),
                    Size = new Size(52, cardH),
                    Text = "✓",
                    FontFamily = NuvioThemeTokens.PrimaryFontFamily,
                    PixelSize = 28f,
                    TextColor = Color.White,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                };
                NuvioUiComponents.ApplyFontWeight(checkLbl, "extraBold");
                card.Add(checkLbl);
            }

            card.FocusGained += (_, _) =>
            {
                holder.RaiseToTop();
                titleLbl.TextColor = NuvioThemeTokens.FromHex("#111113");
                if (subLbl is not null) subLbl.TextColor = NuvioThemeTokens.FromHex("#48484A");
                if (checkLbl is not null) checkLbl.TextColor = NuvioThemeTokens.FromHex("#111113");
            };
            card.FocusLost += (_, _) =>
            {
                titleLbl.TextColor = Color.White;
                if (subLbl is not null) subLbl.TextColor = new Color(1f, 1f, 1f, 0.78f);
                if (checkLbl is not null) checkLbl.TextColor = Color.White;
            };

            string val = choice.Value;
            card.Activated += (_, _) =>
            {
                _inSubPicker = false;
                _subPickerContainer.Hide();
                _mainContainer.Show();
                onSelect(val);
                RestoreFocusToSavedRow();
            };

            _subPickerCards.Add(card);
            _subPickerList.AddEntry(holder, holderH, card);
        }

        for (int i = 0; i < _subPickerCards.Count; i++)
        {
            _subPickerCards[i].UpFocusableView = i > 0 ? _subPickerCards[i - 1] : _subPickerCards[i];
            _subPickerCards[i].DownFocusableView = i + 1 < _subPickerCards.Count ? _subPickerCards[i + 1] : _subPickerCards[i];
            _subPickerCards[i].LeftFocusableView = _subPickerCards[i];
            _subPickerCards[i].RightFocusableView = _subPickerCards[i];
        }

        _mainContainer.Hide();
        _subPickerContainer.Show();
        if (_subPickerCards.Count > 0)
        {
            _subPickerList.ScrollToIndex(selectedIdx, animate: false);
            FocusManager.Instance.SetCurrentFocusView(_subPickerCards[selectedIdx]);
        }
    }

    private void OpenAmbientCatalogMultiPicker(List<string> initialSelected)
    {
        var curFocused = FocusManager.Instance.GetCurrentFocusView() as NuvioFocusableCard;
        int curIdx = curFocused is not null ? _cards.IndexOf(curFocused) : -1;
        if (curIdx >= 0 && curIdx < _cardKeys.Count)
        {
            _returnRowIndex = curIdx;
            _focusedRowKey = _cardKeys[curIdx];
        }
        _inSubPicker = true;
        _subPickerTitle.Text = $"{L.T("settings.ambient_catalogs")} (máx. {AmbientModeConstants.MaxCatalogs})";
        _subPickerIcon.ResourceUrl = EnsureOutlineIconSvg("puzzle");

        var selected = new List<string>(initialSelected);

        void RenderChoices(int focusIdx)
        {
            _subPickerList.ClearEntries();
            _subPickerCards.Clear();

            var entries = new List<(string Key, string Title, string Subtitle, bool IsChecked, bool IsClear)>();
            entries.Add(("__clear__", L.T("settings.ambient_catalogs_clear"), L.T("settings.ambient_catalogs_default"), selected.Count == 0, true));
            foreach (var c in _availableCatalogs)
            {
                bool isSel = selected.Any(k => string.Equals(k, c.Key, StringComparison.OrdinalIgnoreCase));
                entries.Add((c.Key, c.Title, c.Source, isSel, false));
            }

            for (int i = 0; i < entries.Count; i++)
            {
                var entry = entries[i];
                var holder = new View { Size = new Size(940, 86), BackgroundColor = Color.Transparent };
                var card = new NuvioFocusableCard(
                    width: 800f, height: 78f,
                    normalBackground: NuvioUiComponents.SettingsPillNormalBg,
                    focusedBackground: Color.White,
                    focusRingColor: Color.Transparent,
                    cornerRadius: 20f, focusedScale: 1.035f, borderless: true, enableDepthShadow: false)
                {
                    Position = new Position(48, 4)
                };
                holder.Add(card);

                var titleLbl = new TextLabel
                {
                    Position = new Position(28, 11),
                    Size = new Size(668, 34),
                    Text = entry.Title,
                    FontFamily = NuvioThemeTokens.PrimaryFontFamily,
                    PixelSize = 27f,
                    TextColor = Color.White,
                    VerticalAlignment = VerticalAlignment.Center,
                    Ellipsis = true
                };
                NuvioUiComponents.ApplyFontWeight(titleLbl, "extraBold");
                card.Add(titleLbl);

                var subLbl = new TextLabel
                {
                    Position = new Position(28, 44),
                    Size = new Size(668, 26),
                    Text = entry.Subtitle,
                    FontFamily = NuvioThemeTokens.PrimaryFontFamily,
                    PixelSize = 19f,
                    TextColor = new Color(1f, 1f, 1f, 0.78f),
                    VerticalAlignment = VerticalAlignment.Center,
                    Ellipsis = true
                };
                NuvioUiComponents.ApplyFontWeight(subLbl, "bold");
                card.Add(subLbl);

                TextLabel? checkLbl = null;
                if (entry.IsChecked)
                {
                    checkLbl = new TextLabel
                    {
                        Position = new Position(728, 0),
                        Size = new Size(52, 78),
                        Text = "✓",
                        FontFamily = NuvioThemeTokens.PrimaryFontFamily,
                        PixelSize = 30f,
                        TextColor = Color.White,
                        HorizontalAlignment = HorizontalAlignment.Center,
                        VerticalAlignment = VerticalAlignment.Center
                    };
                    NuvioUiComponents.ApplyFontWeight(checkLbl, "extraBold");
                    card.Add(checkLbl);
                }

                card.FocusGained += (_, _) =>
                {
                    holder.RaiseToTop();
                    titleLbl.TextColor = NuvioThemeTokens.FromHex("#111113");
                    subLbl.TextColor = NuvioThemeTokens.FromHex("#48484A");
                    if (checkLbl is not null) checkLbl.TextColor = NuvioThemeTokens.FromHex("#111113");
                };
                card.FocusLost += (_, _) =>
                {
                    titleLbl.TextColor = Color.White;
                    subLbl.TextColor = new Color(1f, 1f, 1f, 0.78f);
                    if (checkLbl is not null) checkLbl.TextColor = Color.White;
                };

                int myIdx = i;
                card.Activated += (_, _) =>
                {
                    if (entry.IsClear)
                    {
                        selected.Clear();
                    }
                    else
                    {
                        int existing = selected.FindIndex(k => string.Equals(k, entry.Key, StringComparison.OrdinalIgnoreCase));
                        if (existing >= 0)
                        {
                            selected.RemoveAt(existing);
                        }
                        else if (selected.Count < AmbientModeConstants.MaxCatalogs)
                        {
                            selected.Add(entry.Key);
                        }
                    }

                    _settings = _settings with { AmbientModeCatalogKeys = new List<string>(selected) };
                    SettingsChanged?.Invoke(_settings);
                    RenderChoices(myIdx);
                };

                _subPickerCards.Add(card);
                _subPickerList.AddEntry(holder, 86f, card);
            }

            for (int i = 0; i < _subPickerCards.Count; i++)
            {
                _subPickerCards[i].UpFocusableView = i > 0 ? _subPickerCards[i - 1] : _subPickerCards[i];
                _subPickerCards[i].DownFocusableView = i + 1 < _subPickerCards.Count ? _subPickerCards[i + 1] : _subPickerCards[i];
                _subPickerCards[i].LeftFocusableView = _subPickerCards[i];
                _subPickerCards[i].RightFocusableView = _subPickerCards[i];
            }

            if (_subPickerCards.Count > 0)
            {
                FocusManager.Instance.SetCurrentFocusView(_subPickerCards[Math.Clamp(focusIdx, 0, _subPickerCards.Count - 1)]);
            }
        }

        _mainContainer.Hide();
        _subPickerContainer.Show();
        RenderChoices(0);
    }

    private void CloseSubPicker()
    {
        _inSubPicker = false;
        _subPickerContainer.Hide();
        _mainContainer.Show();
        RebuildRows(keepFocusIndex: true);
    }

    private void UpdateSettings(AppUserSettings next)
    {
        _settings = next;
        SettingsChanged?.Invoke(next);
        _statusToast.Text = "Ajuste salvo";
        RebuildRows(keepFocusIndex: true);
    }

    private void AddSectionLabel(string text)
    {
        var lbl = new TextLabel
        {
            Position = new Position(76, 14),
            Size = new Size(760, 26),
            Text = text,
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 19f,
            TextColor = new Color(1f, 1f, 1f, 0.76f),
            VerticalAlignment = VerticalAlignment.Bottom
        };
        NuvioUiComponents.ApplyFontWeight(lbl, "extraBold");
        var host = new View
        {
            Size = new Size(940, 42),
            BackgroundColor = Color.Transparent
        };
        host.Add(lbl);
        _list.AddEntry(host, 42f);
    }

    private void AddPillRow(string title, string value, string iconKey, bool showChevron, Action onActivated)
    {
        var holder = new View
        {
            Size = new Size(940, 66),
            BackgroundColor = Color.Transparent
        };
        var card = new NuvioFocusableCard(
            width: 800f, height: 58f,
            normalBackground: NuvioUiComponents.SettingsPillNormalBg,
            focusedBackground: Color.White,
            focusRingColor: Color.Transparent,
            cornerRadius: 29f, focusedScale: 1.035f, borderless: true, enableDepthShadow: false)
        {
            Position = new Position(48, 4)
        };
        holder.Add(card);

        var titleLbl = new TextLabel
        {
            Position = new Position(28, 0),
            Size = new Size(446, 58),
            Text = title,
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 25f,
            TextColor = Color.White,
            VerticalAlignment = VerticalAlignment.Center,
            Ellipsis = true
        };
        NuvioUiComponents.ApplyFontWeight(titleLbl, "extraBold");
        card.Add(titleLbl);

        var valLbl = new TextLabel
        {
            Position = new Position(478, 0),
            Size = new Size(showChevron ? 264 : 294, 58),
            Text = value,
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 23f,
            TextColor = new Color(1f, 1f, 1f, 0.84f),
            HorizontalAlignment = HorizontalAlignment.End,
            VerticalAlignment = VerticalAlignment.Center,
            Ellipsis = true
        };
        NuvioUiComponents.ApplyFontWeight(valLbl, "bold");
        card.Add(valLbl);

        TextLabel? chevLbl = null;
        if (showChevron)
        {
            chevLbl = new TextLabel
            {
                Position = new Position(748, 0),
                Size = new Size(36, 58),
                Text = "›",
                FontFamily = NuvioThemeTokens.PrimaryFontFamily,
                PixelSize = 30f,
                TextColor = new Color(1f, 1f, 1f, 0.80f),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
            NuvioUiComponents.ApplyFontWeight(chevLbl, "extraBold");
            card.Add(chevLbl);
        }

        int myIndex = _cards.Count;
        string rowKey = title;
        int listEntryIdx = _list.Count;
        card.FocusGained += (_, _) =>
        {
            _returnRowIndex = myIndex;
            _focusedRowKey = rowKey;
            holder.RaiseToTop();
            SetLeftIcon(iconKey);
            titleLbl.TextColor = NuvioThemeTokens.FromHex("#111113");
            valLbl.TextColor = NuvioThemeTokens.FromHex("#55555B");
            if (chevLbl is not null) chevLbl.TextColor = NuvioThemeTokens.FromHex("#55555B");
        };
        card.FocusLost += (_, _) =>
        {
            titleLbl.TextColor = Color.White;
            valLbl.TextColor = new Color(1f, 1f, 1f, 0.84f);
            if (chevLbl is not null) chevLbl.TextColor = new Color(1f, 1f, 1f, 0.80f);
        };
        card.Activated += (_, _) =>
        {
            _returnRowIndex = myIndex;
            _focusedRowKey = rowKey;
            onActivated();
        };
        _cards.Add(card);
        _cardKeys.Add(rowKey);
        _cardListEntryIndices.Add(listEntryIdx);
        _list.AddEntry(holder, 66f, card);
    }

    private void SetLeftIcon(string key)
    {
        try
        {
            _leftIcon.ResourceUrl = EnsureOutlineIconSvg(key);
        }
        catch { /* ignore */ }
    }

    private static string EnsureOutlineIconSvg(string key)
    {
        var path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"nuvio_tvos_settings_v2_{key}.svg");
        if (System.IO.File.Exists(path)) return path;

        string body = key switch
        {
            "user" =>
                "<circle cx='120' cy='84' r='38' fill='none' stroke='#B4B9CB' stroke-width='10'/>" +
                "<path d='M48 196 C48 152 80 132 120 132 C160 132 192 152 192 196' fill='none' stroke='#B4B9CB' stroke-width='10' stroke-linecap='round'/>" +
                "<circle cx='120' cy='120' r='104' fill='none' stroke='#B4B9CB' stroke-width='10'/>",
            "sliders" =>
                "<line x1='36' y1='72' x2='204' y2='72' stroke='#B4B9CB' stroke-width='10' stroke-linecap='round'/>" +
                "<circle cx='92' cy='72' r='18' fill='#2B303D' stroke='#B4B9CB' stroke-width='10'/>" +
                "<line x1='36' y1='120' x2='204' y2='120' stroke='#B4B9CB' stroke-width='10' stroke-linecap='round'/>" +
                "<circle cx='156' cy='120' r='18' fill='#2B303D' stroke='#B4B9CB' stroke-width='10'/>" +
                "<line x1='36' y1='168' x2='204' y2='168' stroke='#B4B9CB' stroke-width='10' stroke-linecap='round'/>" +
                "<circle cx='108' cy='168' r='18' fill='#2B303D' stroke='#B4B9CB' stroke-width='10'/>",
            "puzzle" =>
                "<rect x='40' y='40' width='68' height='68' rx='16' fill='none' stroke='#B4B9CB' stroke-width='10'/>" +
                "<rect x='132' y='40' width='68' height='68' rx='16' fill='none' stroke='#B4B9CB' stroke-width='10'/>" +
                "<rect x='40' y='132' width='68' height='68' rx='16' fill='none' stroke='#B4B9CB' stroke-width='10'/>" +
                "<rect x='132' y='132' width='68' height='68' rx='16' fill='none' stroke='#B4B9CB' stroke-width='10'/>",
            "gear" =>
                "<circle cx='120' cy='120' r='36' fill='none' stroke='#B4B9CB' stroke-width='10'/>" +
                "<circle cx='120' cy='120' r='78' fill='none' stroke='#B4B9CB' stroke-width='10' stroke-dasharray='26 16'/>",
            _ => // Nuvio TV Globe outline matching reference photo
                "<circle cx='120' cy='120' r='98' fill='none' stroke='#B4B9CB' stroke-width='10'/>" +
                "<ellipse cx='120' cy='120' rx='46' ry='98' fill='none' stroke='#B4B9CB' stroke-width='10'/>" +
                "<line x1='22' y1='120' x2='218' y2='120' stroke='#B4B9CB' stroke-width='10'/>" +
                "<path d='M36 74 Q120 98 204 74' fill='none' stroke='#B4B9CB' stroke-width='10'/>" +
                "<path d='M36 166 Q120 142 204 166' fill='none' stroke='#B4B9CB' stroke-width='10'/>"
        };

        string svg = $"<svg xmlns='http://www.w3.org/2000/svg' width='240' height='240' viewBox='0 0 240 240'>{body}</svg>";
        System.IO.File.WriteAllText(path, svg);
        return path;
    }

    private static string FormatAudioLang(string code) =>
        MediaLanguageCatalog.GetDisplayName(code, isAudio: true, originalLabel: L.T("settings.lang_original"), disabledLabel: L.T("common.disabled"));

    private static string FormatSubtitleLang(string code) =>
        MediaLanguageCatalog.GetDisplayName(code, isAudio: false, originalLabel: L.T("settings.lang_original"), disabledLabel: L.T("common.disabled"));

    private static string FormatDebridProvider(string? provider) => (provider ?? string.Empty).Trim().ToLowerInvariant() switch
    {
        "torbox" => "TorBox",
        "realdebrid" => "Real-Debrid",
        "premiumize" => "Premiumize",
        _ => "Automático"
    };

    private static string FormatSubColor(string hex) => hex switch
    {
        "#FFFF00" => "Amarelo",
        "#38BDF8" => "Azul Claro",
        _ => "Branco"
    };

    private static string FormatAccent(string accent) => accent switch
    {
        "crimson" => "Crimson",
        "emerald" => "Emerald",
        "violet" => "Violet",
        _ => "Ocean"
    };
}
