using Nuvio.Tizen.Core.Localization;
using Nuvio.Tizen.Poc.Theme;
using Tizen.NUI;
using Tizen.NUI.BaseComponents;

namespace Nuvio.Tizen.Poc.UI.Player;

/// <summary>
/// Aviso "Ainda está assistindo?" no estilo exato do menu de sair do Nuvio Samsung (NuvioExitDialogOverlay):
/// - Cápsula centralizada Liquid Glass (#1C1C1E 0.78 + GPU BackgroundBlur 38 + borda hairline + sombra profunda)
/// - Contador regressivo de 60 segundos (paridade com PlayerRuntimeControllerStillWatching do Nuvio Android)
/// - Botões pill [Continuar] e [Sair] com animação scale-up/scale-down e foco preso no modal
/// </summary>
public sealed class PlayerStillWatchingOverlay : View
{
    private const int DefaultCountdownSeconds = 60;

    private readonly View _scrim;
    private readonly View _dialog;
    private readonly TextLabel _titleLbl;
    private readonly TextLabel _subtitleLbl;
    private readonly NuvioFocusableCard _continueBtn;
    private readonly TextLabel _continueLbl;
    private readonly NuvioFocusableCard _exitBtn;
    private readonly TextLabel _exitLbl;
    private readonly global::Tizen.NUI.Timer _countdownTimer;

    private Animation? _dialogAnim;
    private bool _isOpen;
    private int _remainingSec;
    private string _nextEpisodeSummary = string.Empty;

    public bool IsOpen => _isOpen;

    public event Action? ContinueRequested;
    public event Action? ExitRequested;

    public PlayerStillWatchingOverlay()
    {
        Size = new Size(NuvioThemeTokens.ViewportWidth, NuvioThemeTokens.ViewportHeight);
        Position = new Position(0, 0);
        BackgroundColor = Color.Transparent;

        _scrim = new View
        {
            Size = new Size(NuvioThemeTokens.ViewportWidth, NuvioThemeTokens.ViewportHeight),
            Position = new Position(0, 0),
            BackgroundColor = new Color(0f, 0f, 0f, 0.34f)
        };
        Add(_scrim);

        const float dialogW = 660f;
        const float dialogH = 264f;
        _dialog = new View
        {
            Position = new Position(
                (NuvioThemeTokens.ViewportWidth - dialogW) / 2f,
                (NuvioThemeTokens.ViewportHeight - dialogH) / 2f),
            Size = new Size(dialogW, dialogH),
            BackgroundColor = NuvioThemeTokens.FromHex("#1C1C1E", 0.78f),
            CornerRadius = NuvioThemeTokens.UniformRadius(42f),
            CornerRadiusPolicy = VisualTransformPolicyType.Absolute,
            BorderlineWidth = 1.2f,
            BorderlineColor = new Color(1f, 1f, 1f, 0.16f),
            PivotPoint = new Position(0.5f, 0.5f, 0.0f)
        };
        UiAnimationHelper.TryApplyBackgroundBlur(_dialog, 38f);
        NuvioUiComponents.ApplyDepthShadow(_dialog, blurRadius: 38f, opacity: 0.62f, offsetY: 18f, extents: 6f);
        Add(_dialog);

        _titleLbl = new TextLabel
        {
            Position = new Position(42, 34),
            Size = new Size(dialogW - 84f, 44),
            Text = L.T("player.still_watching"),
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 30f,
            TextColor = Color.White,
            HorizontalAlignment = HorizontalAlignment.Begin,
            VerticalAlignment = VerticalAlignment.Center
        };
        NuvioUiComponents.ApplyFontWeight(_titleLbl, "bold");
        _dialog.Add(_titleLbl);

        _subtitleLbl = new TextLabel
        {
            Position = new Position(42, 84),
            Size = new Size(dialogW - 84f, 54),
            Text = string.Empty,
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 21f,
            TextColor = new Color(1f, 1f, 1f, 0.78f),
            MultiLine = true,
            Ellipsis = true
        };
        _dialog.Add(_subtitleLbl);

        const float btnW = 276f;
        const float btnH = 66f;
        const float btnY = 160f;

        _continueBtn = CreatePillButton(42f, btnY, btnW, btnH, L.T("common.continue"), out _continueLbl);
        _continueBtn.Activated += (_, _) =>
        {
            Close(notifyExit: false);
            ContinueRequested?.Invoke();
        };
        _dialog.Add(_continueBtn);

        _exitBtn = CreatePillButton(42f + btnW + 24f, btnY, btnW, btnH, L.T("player.still_watching_exit"), out _exitLbl);
        _exitBtn.Activated += (_, _) =>
        {
            Close(notifyExit: true);
        };
        _dialog.Add(_exitBtn);

        _continueBtn.LeftFocusableView = _continueBtn;
        _continueBtn.RightFocusableView = _exitBtn;
        _continueBtn.UpFocusableView = _continueBtn;
        _continueBtn.DownFocusableView = _continueBtn;

        _exitBtn.LeftFocusableView = _continueBtn;
        _exitBtn.RightFocusableView = _exitBtn;
        _exitBtn.UpFocusableView = _exitBtn;
        _exitBtn.DownFocusableView = _exitBtn;

        _countdownTimer = new global::Tizen.NUI.Timer(1000u);
        _countdownTimer.Tick += (_, _) =>
        {
            if (!_isOpen) return false;
            _remainingSec--;
            if (_remainingSec <= 0)
            {
                _countdownTimer.Stop();
                Close(notifyExit: true);
                return false;
            }
            UpdateSubtitle();
            return true;
        };

        SetButtonsFocusable(false);
        Hide();
    }

    private static NuvioFocusableCard CreatePillButton(
        float x,
        float y,
        float width,
        float height,
        string text,
        out TextLabel labelOut)
    {
        var btn = new NuvioFocusableCard(
            width: width,
            height: height,
            normalBackground: new Color(1f, 1f, 1f, 0.16f),
            focusedBackground: Color.White,
            focusRingColor: Color.Transparent,
            cornerRadius: height / 2f,
            focusedScale: 1.05f,
            borderless: true,
            enableDepthShadow: true)
        {
            Position = new Position(x, y)
        };

        var lbl = new TextLabel
        {
            Size = new Size(width, height),
            Text = text,
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 24f,
            TextColor = Color.White,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        NuvioUiComponents.ApplyFontWeight(lbl, "semibold");
        btn.Add(lbl);

        btn.FocusGained += (_, _) => lbl.TextColor = Color.Black;
        btn.FocusLost += (_, _) => lbl.TextColor = Color.White;

        labelOut = lbl;
        return btn;
    }

    private void SetButtonsFocusable(bool enabled)
    {
        _continueBtn.Focusable = enabled;
        _exitBtn.Focusable = enabled;
    }

    public void Open(string? nextEpisodeSummary, int countdownSeconds = DefaultCountdownSeconds)
    {
        _isOpen = true;
        _nextEpisodeSummary = (nextEpisodeSummary ?? string.Empty).Trim();
        _remainingSec = Math.Max(10, countdownSeconds);
        UpdateSubtitle();

        SetButtonsFocusable(true);
        Show();
        RaiseToTop();
        UiAnimationHelper.FadeIn(_scrim, 160);
        AnimateOpenScale();
        FocusManager.Instance.SetCurrentFocusView(_continueBtn);

        _countdownTimer.Stop();
        _countdownTimer.Start();
    }

    public void Close(bool notifyExit)
    {
        _countdownTimer.Stop();
        if (!_isOpen && !Visibility)
        {
            if (notifyExit) ExitRequested?.Invoke();
            return;
        }

        _isOpen = false;
        SetButtonsFocusable(false);
        UiAnimationHelper.FadeOutAndHide(_scrim, 140);
        AnimateCloseScale(() =>
        {
            Hide();
            _scrim.Opacity = 1f;
            _scrim.Show();
            _dialog.Opacity = 1f;
            _dialog.Scale = new Vector3(1f, 1f, 1f);
            if (notifyExit) ExitRequested?.Invoke();
        });
    }

    public void HideImmediate()
    {
        _countdownTimer.Stop();
        _isOpen = false;
        SetButtonsFocusable(false);
        Hide();
    }

    private void UpdateSubtitle()
    {
        _subtitleLbl.Text = string.IsNullOrWhiteSpace(_nextEpisodeSummary)
            ? $"A reprodução foi pausada. Saindo do player em {_remainingSec}s."
            : $"Próximo: {_nextEpisodeSummary} · Saindo em {_remainingSec}s";
    }

    private void AnimateOpenScale()
    {
        try
        {
            _dialogAnim?.Stop();
            _dialogAnim?.Dispose();
            _dialog.Opacity = 0.02f;
            _dialog.Scale = new Vector3(0.86f, 0.86f, 1f);
            var anim = new Animation(200)
            {
                DefaultAlphaFunction = new AlphaFunction(AlphaFunction.BuiltinFunctions.EaseOutSine)
            };
            anim.AnimateTo(_dialog, "Opacity", 1.0f);
            anim.AnimateTo(_dialog, "Scale", new Vector3(1f, 1f, 1f));
            _dialogAnim = anim;
            anim.Finished += (_, _) =>
            {
                if (ReferenceEquals(_dialogAnim, anim)) _dialogAnim = null;
                try { anim.Dispose(); } catch { }
            };
            anim.Play();
        }
        catch
        {
            _dialog.Opacity = 1.0f;
            _dialog.Scale = new Vector3(1f, 1f, 1f);
        }
    }

    private void AnimateCloseScale(Action onDone)
    {
        try
        {
            _dialogAnim?.Stop();
            _dialogAnim?.Dispose();
            var anim = new Animation(150)
            {
                DefaultAlphaFunction = new AlphaFunction(AlphaFunction.BuiltinFunctions.EaseIn)
            };
            anim.AnimateTo(_dialog, "Opacity", 0.0f);
            anim.AnimateTo(_dialog, "Scale", new Vector3(0.90f, 0.90f, 1f));
            _dialogAnim = anim;
            anim.Finished += (_, _) =>
            {
                if (ReferenceEquals(_dialogAnim, anim)) _dialogAnim = null;
                try { anim.Dispose(); } catch { }
                onDone();
            };
            anim.Play();
        }
        catch
        {
            onDone();
        }
    }
}
