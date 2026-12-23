using Nuvio.Tizen.Core.Diagnostics;
using Nuvio.Tizen.Core.Localization;
using Nuvio.Tizen.Core.Models;
using Nuvio.Tizen.Poc.Theme;
using Nuvio.Tizen.Poc.UI.Player;
using Tizen.NUI;
using Tizen.NUI.BaseComponents;

namespace Nuvio.Tizen.Poc.UI;

/// <summary>
/// Modo Ambiente (Ambient Mode) limpo e cinematográfico (1920x1080), em paridade com Nuvio Android:
/// - Foto em alta resolução com movimento Ken Burns suave (7 trajetórias lentas de zoom/pan)
/// - Apenas tipo + nota acima da logo (ex.: "Filme  ·  ★ 8.4" + Clearlogo limpa no canto inferior esquerdo)
/// - Pré-carrega a próxima imagem e logo em disco + GPU antes de trocar
/// - Transição por crossfade suave (1300ms) entre fotos e fade suave no bloco de logo/metadados
/// </summary>
public sealed class AmbientModeOverlay : View
{
    private const uint SlideHoldMs = 10_500u;
    private const int MotionDurationMs = 13_500;
    private const int CrossfadeMs = 1300;
    private const int OverlayFadeInMs = 900;
    private const int OverlayFadeOutMs = 400;

    private readonly PosterImageCache _imageCache;
    private readonly View _backdropStage;
    private View _activeHost;
    private ImageView _activeImg;
    private View _standbyHost;
    private ImageView _standbyImg;

    private readonly View _bottomScrim;
    private readonly View _infoGroup;
    private readonly TextLabel _metaLabel;
    private readonly ImageView _logoImg;
    private readonly TextLabel _titleFallbackLbl;

    private readonly global::Tizen.NUI.Timer _holdTimer;
    private global::Tizen.NUI.Timer? _standbyWaitTimer;
    private Animation? _overlayFadeAnim;
    private Animation? _crossfadeAnim;
    private Animation? _activeMotionAnim;
    private Animation? _standbyMotionAnim;
    private Animation? _infoFadeAnim;

    private List<AmbientSlide> _slides = new();
    private int _currentIndex;
    private int _sessionGen;
    private bool _standbyPrepared;
    private string _standbyExpectedUrl = string.Empty;
    private AmbientMotionPreset? _lastMotion;

    public bool IsShowing => Visibility;

    public AmbientModeOverlay(PosterImageCache imageCache)
    {
        _imageCache = imageCache;
        Size = new Size(NuvioThemeTokens.ViewportWidth, NuvioThemeTokens.ViewportHeight);
        Position = new Position(0, 0);
        BackgroundColor = Color.Black;
        ClippingMode = ClippingModeType.ClipToBoundingBox;
        Opacity = 0f;

        _backdropStage = new View
        {
            Position = new Position(0, 0),
            Size = new Size(NuvioThemeTokens.ViewportWidth, NuvioThemeTokens.ViewportHeight),
            BackgroundColor = Color.Black,
            ClippingMode = ClippingModeType.ClipToBoundingBox
        };
        Add(_backdropStage);

        (_standbyHost, _standbyImg) = CreateSlideHost();
        (_activeHost, _activeImg) = CreateSlideHost();
        _standbyHost.Opacity = 0f;
        _activeHost.Opacity = 0f;
        _backdropStage.Add(_standbyHost);
        _backdropStage.Add(_activeHost);

        // Degradê discreto apenas na base para leitura impecável da logo e nota
        _bottomScrim = PlayerVisualHelper.CreateVerticalGradient(
            0f, 560f, NuvioThemeTokens.ViewportWidth, 520f,
            (0.0f, Color.Transparent),
            (0.55f, NuvioThemeTokens.FromHex("#000000", 0.34f)),
            (1.0f, NuvioThemeTokens.FromHex("#000000", 0.78f)));
        Add(_bottomScrim);

        // Bloco limpo no canto inferior esquerdo: Tipo · Nota acima da Logo
        _infoGroup = new View
        {
            Position = new Position(88, 728),
            Size = new Size(760, 276),
            BackgroundColor = Color.Transparent,
            Opacity = 0f
        };
        Add(_infoGroup);

        _metaLabel = new TextLabel
        {
            Position = new Position(0, 54),
            Size = new Size(720, 36),
            Text = string.Empty,
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 23f,
            TextColor = new Color(1f, 1f, 1f, 0.92f),
            VerticalAlignment = VerticalAlignment.Center,
            TextShadow = new TextShadow(Color.Black, new Vector2(0f, 2f), 6f),
            Ellipsis = true
        };
        NuvioUiComponents.ApplyFontWeight(_metaLabel, "bold");
        _infoGroup.Add(_metaLabel);

        _logoImg = new ImageView
        {
            Position = new Position(0, 100),
            Size = new Size(520, 154),
            FittingMode = FittingModeType.ShrinkToFit
        };
        _logoImg.Hide();
        _infoGroup.Add(_logoImg);

        _titleFallbackLbl = new TextLabel
        {
            Position = new Position(0, 104),
            Size = new Size(740, 140),
            Text = string.Empty,
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 54f,
            TextColor = Color.White,
            VerticalAlignment = VerticalAlignment.Top,
            MultiLine = true,
            TextShadow = new TextShadow(Color.Black, new Vector2(0f, 3f), 8f),
            Ellipsis = true
        };
        NuvioUiComponents.ApplyFontWeight(_titleFallbackLbl, "bold");
        _titleFallbackLbl.Hide();
        _infoGroup.Add(_titleFallbackLbl);

        _holdTimer = new global::Tizen.NUI.Timer(SlideHoldMs);
        _holdTimer.Tick += (_, _) =>
        {
            _holdTimer.Stop();
            AdvanceToNextSlide();
            return false;
        };

        Hide();
    }

    private static (View Host, ImageView Img) CreateSlideHost()
    {
        var host = new View
        {
            Size = new Size(NuvioThemeTokens.ViewportWidth, NuvioThemeTokens.ViewportHeight),
            ParentOrigin = Position.ParentOriginCenter,
            PivotPoint = Position.PivotPointCenter,
            PositionUsesPivotPoint = true,
            Position = new Position(0, 0),
            BackgroundColor = Color.Transparent
        };
        var img = new ImageView
        {
            Position = new Position(0, 0),
            Size = new Size(NuvioThemeTokens.ViewportWidth, NuvioThemeTokens.ViewportHeight),
            FittingMode = FittingModeType.ScaleToFill
        };
        host.Add(img);
        return (host, img);
    }

    public void Open(IReadOnlyList<AmbientSlide> slides)
    {
        if (slides.Count == 0) return;

        StopAllAnimationsAndTimers();
        int gen = ++_sessionGen;
        _slides = slides.ToList();
        _currentIndex = 0;
        _standbyPrepared = false;
        _standbyExpectedUrl = string.Empty;
        _lastMotion = null;

        _activeHost.Opacity = 0f;
        _standbyHost.Opacity = 0f;
        _infoGroup.Opacity = 0f;

        Show();
        RaiseToTop();

        // Fade-in suave da camada inteira do Modo Ambiente (900ms)
        try
        {
            _overlayFadeAnim = new Animation(OverlayFadeInMs)
            {
                DefaultAlphaFunction = new AlphaFunction(AlphaFunction.BuiltinFunctions.EaseOutSine)
            };
            _overlayFadeAnim.AnimateTo(this, "Opacity", 1.0f);
            _overlayFadeAnim.Play();
        }
        catch
        {
            Opacity = 1.0f;
        }

        NuvioDiagnosticsLog.Write("HOME", $"Modo Ambiente iniciado ({_slides.Count} slides)");
        ShowInitialSlide(gen);
    }

    public void Dismiss()
    {
        if (!Visibility) return;

        int gen = ++_sessionGen;
        StopAllAnimationsAndTimers();

        try
        {
            _overlayFadeAnim = new Animation(OverlayFadeOutMs)
            {
                DefaultAlphaFunction = new AlphaFunction(AlphaFunction.BuiltinFunctions.EaseOut)
            };
            _overlayFadeAnim.AnimateTo(this, "Opacity", 0.0f);
            _overlayFadeAnim.Finished += (_, _) =>
            {
                if (gen != _sessionGen) return;
                HideAndReleaseTextures();
            };
            _overlayFadeAnim.Play();
        }
        catch
        {
            HideAndReleaseTextures();
        }
    }

    private void HideAndReleaseTextures()
    {
        Hide();
        Opacity = 0f;
        _imageCache.ReleaseFrom(_activeImg, resetOpacityToZero: true);
        _imageCache.ReleaseFrom(_standbyImg, resetOpacityToZero: true);
        _imageCache.ReleaseFrom(_logoImg, resetOpacityToZero: true);
    }

    private void ShowInitialSlide(int gen)
    {
        if (_slides.Count == 0 || gen != _sessionGen) return;
        var slide = _slides[0];

        _activeHost.RaiseToTop();
        _activeHost.Opacity = 0f;
        bool shown = false;
        EventHandler<ImageView.ResourceReadyEventArgs>? onReady = null;

        void RevealFirst()
        {
            if (shown) return;
            shown = true;
            try { _activeImg.ResourceReady -= onReady; } catch { }
            StopStandbyWaitTimer();
            if (gen != _sessionGen || !Visibility) return;

            ApplySlideInfo(slide);
            StartKenBurnsMotion(_activeHost, ref _activeMotionAnim);

            try
            {
                _crossfadeAnim?.Stop();
                _crossfadeAnim?.Dispose();
                _crossfadeAnim = new Animation(1000)
                {
                    DefaultAlphaFunction = new AlphaFunction(AlphaFunction.BuiltinFunctions.EaseInOutSine)
                };
                _crossfadeAnim.AnimateTo(_activeHost, "Opacity", 1.0f);
                _crossfadeAnim.AnimateTo(_infoGroup, "Opacity", 1.0f, 220, 650);
                _crossfadeAnim.Play();
            }
            catch
            {
                _activeHost.Opacity = 1.0f;
                _infoGroup.Opacity = 1.0f;
            }

            if (_slides.Count > 1)
            {
                PreloadStandbySlide(1, gen);
                _holdTimer.Start();
            }
        }

        onReady = (_, _) => RevealFirst();
        _activeImg.ResourceReady += onReady;
        _imageCache.LoadInto(_activeImg, slide.BackdropUrl, isBackdrop: true, desiredWidth: 1920, desiredHeight: 1080, upgradeSmallTmdb: true);

        if (_activeImg.LoadingStatus == ImageView.LoadingStatusType.Ready && !string.IsNullOrEmpty(_activeImg.ResourceUrl))
        {
            RevealFirst();
        }
        else
        {
            ArmStandbyWaitTimer(2500u, RevealFirst);
        }
    }

    private void PreloadStandbySlide(int nextIndex, int gen)
    {
        if (_slides.Count <= 1 || gen != _sessionGen) return;
        var next = _slides[nextIndex % _slides.Count];

        // Pré-carrega em disco a foto em alta resolução e a logo do próximo slide (e do slide seguinte)
        _imageCache.Preload(next.BackdropUrl, isBackdrop: true, maxWidthHint: 1920, upgradeSmallTmdb: true);
        if (!string.IsNullOrWhiteSpace(next.LogoUrl))
        {
            _imageCache.Preload(next.LogoUrl, isBackdrop: true, maxWidthHint: 500);
        }
        if (_slides.Count > 2)
        {
            var afterNext = _slides[(nextIndex + 1) % _slides.Count];
            _imageCache.Preload(afterNext.BackdropUrl, isBackdrop: true, maxWidthHint: 1920, upgradeSmallTmdb: true);
        }

        // Já envia para o buffer standby (atrás do ativo) para o DALi decodificar na GPU antes da hora de trocar!
        _standbyPrepared = false;
        _standbyExpectedUrl = next.BackdropUrl;
        _standbyHost.Opacity = 0.01f;
        _standbyHost.Show();
        _activeHost.RaiseToTop();

        try { _standbyImg.ResourceUrl = string.Empty; } catch { }

        EventHandler<ImageView.ResourceReadyEventArgs>? onReady = null;
        onReady = (_, _) =>
        {
            try { _standbyImg.ResourceReady -= onReady; } catch { }
            if (gen == _sessionGen && string.Equals(_standbyExpectedUrl, next.BackdropUrl, StringComparison.Ordinal))
            {
                _standbyPrepared = true;
            }
        };
        _standbyImg.ResourceReady += onReady;
        _imageCache.LoadInto(_standbyImg, next.BackdropUrl, isBackdrop: true, desiredWidth: 1920, desiredHeight: 1080, upgradeSmallTmdb: true);
        if (_standbyImg.LoadingStatus == ImageView.LoadingStatusType.Ready && !string.IsNullOrEmpty(_standbyImg.ResourceUrl))
        {
            try { _standbyImg.ResourceReady -= onReady; } catch { }
            _standbyPrepared = true;
        }
    }

    private void AdvanceToNextSlide()
    {
        if (_slides.Count <= 1 || !Visibility) return;
        int gen = _sessionGen;
        int nextIndex = (_currentIndex + 1) % _slides.Count;
        var nextSlide = _slides[nextIndex];

        if (_standbyPrepared)
        {
            CrossfadeToStandby(nextIndex, nextSlide, gen);
            return;
        }

        // Ainda terminando download/decode da próxima imagem: aguarda ResourceReady (máx 4s) antes de fazer o fade
        bool triggered = false;
        EventHandler<ImageView.ResourceReadyEventArgs>? onReady = null;
        void Go()
        {
            if (triggered) return;
            triggered = true;
            try { _standbyImg.ResourceReady -= onReady; } catch { }
            StopStandbyWaitTimer();
            if (gen != _sessionGen || !Visibility) return;
            CrossfadeToStandby(nextIndex, nextSlide, gen);
        }

        onReady = (_, _) => Go();
        _standbyImg.ResourceReady += onReady;
        if (_standbyImg.LoadingStatus == ImageView.LoadingStatusType.Ready && !string.IsNullOrEmpty(_standbyImg.ResourceUrl))
        {
            Go();
        }
        else
        {
            ArmStandbyWaitTimer(4000u, Go);
        }
    }

    private void CrossfadeToStandby(int nextIndex, AmbientSlide nextSlide, int gen)
    {
        if (gen != _sessionGen || !Visibility) return;
        _currentIndex = nextIndex;

        var outgoingHost = _activeHost;
        var incomingHost = _standbyHost;
        (_activeHost, _standbyHost) = (_standbyHost, _activeHost);
        (_activeImg, _standbyImg) = (_standbyImg, _activeImg);
        (_activeMotionAnim, _standbyMotionAnim) = (_standbyMotionAnim, _activeMotionAnim);

        incomingHost.Opacity = 0f;
        incomingHost.Show();
        incomingHost.RaiseToTop();

        // Inicia o movimento suave Ken Burns da nova foto já durante o crossfade
        StartKenBurnsMotion(incomingHost, ref _activeMotionAnim);

        // Fade suave dos metadados/logo (sai -> troca -> entra suavemente)
        try
        {
            _infoFadeAnim?.Stop();
            _infoFadeAnim?.Dispose();
            _infoFadeAnim = new Animation(360)
            {
                DefaultAlphaFunction = new AlphaFunction(AlphaFunction.BuiltinFunctions.EaseInOutSine)
            };
            _infoFadeAnim.AnimateTo(_infoGroup, "Opacity", 0.0f);
            _infoFadeAnim.Finished += (_, _) =>
            {
                if (gen != _sessionGen || !Visibility) return;
                ApplySlideInfo(nextSlide);
                try
                {
                    _infoFadeAnim?.Dispose();
                    _infoFadeAnim = new Animation(680)
                    {
                        DefaultAlphaFunction = new AlphaFunction(AlphaFunction.BuiltinFunctions.EaseOutSine)
                    };
                    _infoFadeAnim.AnimateTo(_infoGroup, "Opacity", 1.0f);
                    _infoFadeAnim.Play();
                }
                catch
                {
                    _infoGroup.Opacity = 1.0f;
                }
            };
            _infoFadeAnim.Play();
        }
        catch
        {
            ApplySlideInfo(nextSlide);
            _infoGroup.Opacity = 1.0f;
        }

        // Crossfade bem suave entre a foto antiga e a nova (1300ms)
        try
        {
            _crossfadeAnim?.Stop();
            _crossfadeAnim?.Dispose();
            _crossfadeAnim = new Animation(CrossfadeMs)
            {
                DefaultAlphaFunction = new AlphaFunction(AlphaFunction.BuiltinFunctions.EaseInOutSine)
            };
            _crossfadeAnim.AnimateTo(outgoingHost, "Opacity", 0.0f);
            _crossfadeAnim.AnimateTo(incomingHost, "Opacity", 1.0f);
            _crossfadeAnim.Finished += (_, _) =>
            {
                if (gen != _sessionGen || !Visibility) return;
                try { _standbyMotionAnim?.Stop(); } catch { }
                PreloadStandbySlide((_currentIndex + 1) % _slides.Count, gen);
                _holdTimer.Start();
            };
            _crossfadeAnim.Play();
        }
        catch
        {
            outgoingHost.Opacity = 0f;
            incomingHost.Opacity = 1f;
            PreloadStandbySlide((_currentIndex + 1) % _slides.Count, gen);
            _holdTimer.Start();
        }
    }

    private void StartKenBurnsMotion(View host, ref Animation? animSlot)
    {
        var motion = AmbientSlideBuilder.NextMotion(_lastMotion);
        _lastMotion = motion;

        float startX = motion.StartXFrac * NuvioThemeTokens.ViewportWidth;
        float endX = motion.EndXFrac * NuvioThemeTokens.ViewportWidth;
        float startY = motion.StartYFrac * NuvioThemeTokens.ViewportHeight;
        float endY = motion.EndYFrac * NuvioThemeTokens.ViewportHeight;

        try
        {
            animSlot?.Stop();
            animSlot?.Dispose();
            host.Scale = new Vector3(motion.StartScale, motion.StartScale, 1f);
            host.Position = new Position(startX, startY);

            animSlot = new Animation(MotionDurationMs)
            {
                DefaultAlphaFunction = new AlphaFunction(AlphaFunction.BuiltinFunctions.Linear)
            };
            animSlot.AnimateTo(host, "Scale", new Vector3(motion.EndScale, motion.EndScale, 1f));
            animSlot.AnimateTo(host, "PositionX", endX);
            animSlot.AnimateTo(host, "PositionY", endY);
            animSlot.Play();
        }
        catch
        {
            host.Scale = new Vector3(1.03f, 1.03f, 1f);
            host.Position = new Position(0f, 0f);
        }
    }

    private void ApplySlideInfo(AmbientSlide slide)
    {
        _metaLabel.Text = slide.BuildTopMetaLine(L.T("ambient.type_movie"), L.T("ambient.type_series"));

        if (!string.IsNullOrWhiteSpace(slide.LogoUrl))
        {
            _titleFallbackLbl.Hide();
            _logoImg.Show();
            _imageCache.LoadInto(_logoImg, slide.LogoUrl, isBackdrop: true, desiredWidth: 520, desiredHeight: 154);
        }
        else
        {
            _imageCache.ReleaseFrom(_logoImg);
            _logoImg.Hide();
            _titleFallbackLbl.Text = slide.Title.ToUpperInvariant();
            _titleFallbackLbl.Show();
        }
    }

    private void ArmStandbyWaitTimer(uint ms, Action onTimeout)
    {
        StopStandbyWaitTimer();
        var timer = new global::Tizen.NUI.Timer(ms);
        _standbyWaitTimer = timer;
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            onTimeout();
            return false;
        };
        timer.Start();
    }

    private void StopStandbyWaitTimer()
    {
        try
        {
            _standbyWaitTimer?.Stop();
            _standbyWaitTimer?.Dispose();
        }
        catch { }
        _standbyWaitTimer = null;
    }

    private void StopAllAnimationsAndTimers()
    {
        try { _holdTimer.Stop(); } catch { }
        StopStandbyWaitTimer();
        try { _overlayFadeAnim?.Stop(); _overlayFadeAnim?.Dispose(); _overlayFadeAnim = null; } catch { }
        try { _crossfadeAnim?.Stop(); _crossfadeAnim?.Dispose(); _crossfadeAnim = null; } catch { }
        try { _activeMotionAnim?.Stop(); _activeMotionAnim?.Dispose(); _activeMotionAnim = null; } catch { }
        try { _standbyMotionAnim?.Stop(); _standbyMotionAnim?.Dispose(); _standbyMotionAnim = null; } catch { }
        try { _infoFadeAnim?.Stop(); _infoFadeAnim?.Dispose(); _infoFadeAnim = null; } catch { }
    }
}
