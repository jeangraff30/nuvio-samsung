using Nuvio.Tizen.Core.Localization;
using Nuvio.Tizen.Poc.Theme;
using Tizen.NUI;
using Tizen.NUI.BaseComponents;

namespace Nuvio.Tizen.Poc.UI;

/// <summary>
/// Nuvio TV (tvOS 18 Liquid Glass) Floating Exit Confirmation Dialog:
/// - Matches NuvioSidebarOverlay frosted-glass blur aesthetic (#1C1C1E 0.78 + GPU BackgroundBlur 38)
/// - Centered pill-rounded modal ("Deseja sair do Nuvio?" + [Cancelar] [Sair])
/// - Smooth scale-up/scale-down pop animation & strict D-Pad focus trapping
/// </summary>
public sealed class NuvioExitDialogOverlay : View
{
    private readonly View _scrim;
    private readonly View _dialog;
    private readonly NuvioFocusableCard _cancelBtn;
    private readonly TextLabel _cancelLbl;
    private readonly NuvioFocusableCard _exitBtn;
    private readonly TextLabel _exitLbl;

    private Animation? _dialogAnim;
    private bool _isOpen;

    public bool IsOpen => _isOpen;

    public event Action? CancelRequested;
    public event Action? ConfirmExitRequested;

    public NuvioExitDialogOverlay()
    {
        Size = new Size(NuvioThemeTokens.ViewportWidth, NuvioThemeTokens.ViewportHeight);
        Position = new Position(0, 0);
        BackgroundColor = Color.Transparent;

        // Subtle ambient dim so the Home Hero remains softly visible through the frosted glass
        _scrim = new View
        {
            Size = new Size(NuvioThemeTokens.ViewportWidth, NuvioThemeTokens.ViewportHeight),
            Position = new Position(0, 0),
            BackgroundColor = new Color(0f, 0f, 0f, 0.28f)
        };
        Add(_scrim);

        // Centered Frosted Glass Capsule matching NuvioSidebarOverlay
        const float dialogW = 588f;
        const float dialogH = 216f;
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

        var titleLbl = new TextLabel
        {
            Position = new Position(42, 34),
            Size = new Size(dialogW - 84f, 46),
            Text = L.T("exit.title"),
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 29f,
            TextColor = Color.White,
            HorizontalAlignment = HorizontalAlignment.Begin,
            VerticalAlignment = VerticalAlignment.Center
        };
        NuvioUiComponents.ApplyFontWeight(titleLbl, "bold");
        _dialog.Add(titleLbl);

        const float btnW = 244f;
        const float btnH = 66f;
        const float btnY = 112f;

        _cancelBtn = CreatePillButton(38f, btnY, btnW, btnH, L.T("common.cancel"), out _cancelLbl);
        _cancelBtn.Activated += (_, _) => Close(notifyCancel: true);
        _dialog.Add(_cancelBtn);

        _exitBtn = CreatePillButton(38f + btnW + 24f, btnY, btnW, btnH, L.T("exit.confirm"), out _exitLbl);
        _exitBtn.Activated += (_, _) =>
        {
            _isOpen = false;
            SetButtonsFocusable(false);
            ConfirmExitRequested?.Invoke();
        };
        _dialog.Add(_exitBtn);

        // Strict D-Pad focus trapping inside the modal
        _cancelBtn.LeftFocusableView = _cancelBtn;
        _cancelBtn.RightFocusableView = _exitBtn;
        _cancelBtn.UpFocusableView = _cancelBtn;
        _cancelBtn.DownFocusableView = _cancelBtn;

        _exitBtn.LeftFocusableView = _cancelBtn;
        _exitBtn.RightFocusableView = _exitBtn;
        _exitBtn.UpFocusableView = _exitBtn;
        _exitBtn.DownFocusableView = _exitBtn;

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
        _cancelBtn.Focusable = enabled;
        _exitBtn.Focusable = enabled;
    }

    public void Open()
    {
        _isOpen = true;
        SetButtonsFocusable(true);
        Show();
        RaiseToTop();
        UiAnimationHelper.FadeIn(_scrim, 160);
        AnimateOpenScale();
        FocusManager.Instance.SetCurrentFocusView(_exitBtn);
    }

    public void Close(bool notifyCancel = true)
    {
        if (!_isOpen && !Visibility) return;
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
            if (notifyCancel) CancelRequested?.Invoke();
        });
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
                DefaultAlphaFunction = new AlphaFunction(AlphaFunction.BuiltinFunctions.EaseOut)
            };
            anim.AnimateTo(_dialog, "Opacity", 0.0f);
            anim.AnimateTo(_dialog, "Scale", new Vector3(0.88f, 0.88f, 1f));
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
