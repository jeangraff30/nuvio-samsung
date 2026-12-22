using Nuvio.Tizen.Core.Localization;
using System.Runtime.InteropServices;
using Nuvio.Tizen.Core.Utils;
using Nuvio.Tizen.Poc.Theme;
using Tizen.NUI;
using Tizen.NUI.BaseComponents;

namespace Nuvio.Tizen.Poc.UI;

/// <summary>
/// Modal Liquid Glass (estilo NuvioExitDialogOverlay com GPU blur) para parear contas
/// Trakt (Device Code) e Simkl (PIN) na TV com QR Code gerado offline + código grande.
/// </summary>
public sealed class TrackingAuthModalOverlay : View
{
    private const int QrPixelSize = 232;

    private readonly View _scrim;
    private readonly View _dialog;
    private readonly TextLabel _titleLbl;
    private readonly TextLabel _instructionsLbl;
    private readonly TextLabel _urlLbl;
    private readonly TextLabel _codeLbl;
    private readonly TextLabel _statusLbl;
    private readonly ImageView _qrImageView;
    private readonly TextLabel _qrPlaceholderLbl;
    private readonly NuvioFocusableCard _cancelBtn;

    private PixelData? _qrPixelData;
    private ImageUrl? _qrImageUrl;
    private Animation? _dialogAnim;
    private bool _isOpen;

    public bool IsOpen => _isOpen;
    public event Action? CancelRequested;

    public TrackingAuthModalOverlay()
    {
        Size = new Size(NuvioThemeTokens.ViewportWidth, NuvioThemeTokens.ViewportHeight);
        Position = new Position(0, 0);
        BackgroundColor = Color.Transparent;

        _scrim = new View
        {
            Size = new Size(NuvioThemeTokens.ViewportWidth, NuvioThemeTokens.ViewportHeight),
            Position = new Position(0, 0),
            BackgroundColor = new Color(0f, 0f, 0f, 0.36f)
        };
        Add(_scrim);

        const float dialogW = 860f;
        const float dialogH = 440f;
        _dialog = new View
        {
            Position = new Position(
                (NuvioThemeTokens.ViewportWidth - dialogW) / 2f,
                (NuvioThemeTokens.ViewportHeight - dialogH) / 2f),
            Size = new Size(dialogW, dialogH),
            BackgroundColor = NuvioThemeTokens.FromHex("#1C1C1E", 0.84f),
            CornerRadius = NuvioThemeTokens.UniformRadius(42f),
            CornerRadiusPolicy = VisualTransformPolicyType.Absolute,
            BorderlineWidth = 1.2f,
            BorderlineColor = new Color(1f, 1f, 1f, 0.18f),
            PivotPoint = new Position(0.5f, 0.5f, 0.0f)
        };
        UiAnimationHelper.TryApplyBackgroundBlur(_dialog, 38f);
        NuvioUiComponents.ApplyDepthShadow(_dialog, blurRadius: 42f, opacity: 0.65f, offsetY: 18f, extents: 6f);
        Add(_dialog);

        // QR Code branco à esquerda
        var qrBox = new View
        {
            Position = new Position(48, 86),
            Size = new Size(256, 256),
            BackgroundColor = Color.White,
            CornerRadius = NuvioThemeTokens.UniformRadius(24f),
            CornerRadiusPolicy = VisualTransformPolicyType.Absolute
        };
        _dialog.Add(qrBox);

        _qrImageView = new ImageView
        {
            Position = new Position(12, 12),
            Size = new Size(QrPixelSize, QrPixelSize),
            FittingMode = FittingModeType.ScaleToFill
        };
        _qrImageView.Hide();
        qrBox.Add(_qrImageView);

        _qrPlaceholderLbl = new TextLabel
        {
            Position = new Position(12, 12),
            Size = new Size(QrPixelSize, QrPixelSize),
            Text = "Gerando\nQR Code...",
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 20f,
            TextColor = NuvioThemeTokens.FromHex("#1C1C1E"),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            MultiLine = true
        };
        qrBox.Add(_qrPlaceholderLbl);

        // Coluna direita: título, instruções, URL, código, status e botão Cancelar
        const float rightX = 342f;
        const float rightW = dialogW - rightX - 46f;

        _titleLbl = new TextLabel
        {
            Position = new Position(rightX, 46),
            Size = new Size(rightW, 44),
            Text = L.T("tracking.connect_title"),
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 32f,
            TextColor = Color.White,
            Ellipsis = true
        };
        NuvioUiComponents.ApplyFontWeight(_titleLbl, "bold");
        _dialog.Add(_titleLbl);

        _instructionsLbl = new TextLabel
        {
            Position = new Position(rightX, 98),
            Size = new Size(rightW, 56),
            Text = L.T("tracking.scan_hint"),
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 20f,
            TextColor = new Color(1f, 1f, 1f, 0.80f),
            MultiLine = true
        };
        _dialog.Add(_instructionsLbl);

        _urlLbl = new TextLabel
        {
            Position = new Position(rightX, 160),
            Size = new Size(rightW, 30),
            Text = string.Empty,
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 21f,
            TextColor = NuvioThemeTokens.FromHex("#60A5FA"),
            Ellipsis = true
        };
        NuvioUiComponents.ApplyFontWeight(_urlLbl, "semibold");
        _dialog.Add(_urlLbl);

        _codeLbl = new TextLabel
        {
            Position = new Position(rightX, 198),
            Size = new Size(rightW, 64),
            Text = "------",
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 46f,
            TextColor = Color.White
        };
        NuvioUiComponents.ApplyFontWeight(_codeLbl, "bold");
        _dialog.Add(_codeLbl);

        _statusLbl = new TextLabel
        {
            Position = new Position(rightX, 272),
            Size = new Size(rightW, 54),
            Text = L.T("tracking.waiting_auth"),
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 19f,
            TextColor = new Color(1f, 1f, 1f, 0.72f),
            MultiLine = true,
            Ellipsis = true
        };
        _dialog.Add(_statusLbl);

        _cancelBtn = new NuvioFocusableCard(
            width: 220f,
            height: 58f,
            normalBackground: new Color(1f, 1f, 1f, 0.16f),
            focusedBackground: Color.White,
            focusRingColor: Color.Transparent,
            cornerRadius: 29f,
            focusedScale: 1.05f,
            borderless: true,
            enableDepthShadow: true)
        {
            Position = new Position(rightX, 344)
        };
        var cancelLbl = new TextLabel
        {
            Size = new Size(220, 58),
            Text = "Cancelar",
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 22f,
            TextColor = Color.White,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        NuvioUiComponents.ApplyFontWeight(cancelLbl, "semibold");
        _cancelBtn.Add(cancelLbl);
        _cancelBtn.FocusGained += (_, _) => cancelLbl.TextColor = Color.Black;
        _cancelBtn.FocusLost += (_, _) => cancelLbl.TextColor = Color.White;
        _cancelBtn.Activated += (_, _) => Close(notifyCancel: true);
        _cancelBtn.LeftFocusableView = _cancelBtn;
        _cancelBtn.RightFocusableView = _cancelBtn;
        _cancelBtn.UpFocusableView = _cancelBtn;
        _cancelBtn.DownFocusableView = _cancelBtn;
        _dialog.Add(_cancelBtn);

        _cancelBtn.Focusable = false;
        Hide();
    }

    public void OpenLoading(string providerName)
    {
        _isOpen = true;
        _titleLbl.Text = L.F("tracking.connect_provider", providerName);
        _urlLbl.Text = string.Empty;
        _codeLbl.Text = "...";
        _statusLbl.Text = L.F("tracking.requesting_code", providerName);
        _qrImageView.Hide();
        _qrPlaceholderLbl.Text = "Gerando\nQR Code...";
        _qrPlaceholderLbl.Show();

        _cancelBtn.Focusable = true;
        Show();
        RaiseToTop();
        UiAnimationHelper.FadeIn(_scrim, 160);
        AnimateOpenScale();
        FocusManager.Instance.SetCurrentFocusView(_cancelBtn);
    }

    public void ShowCode(string providerName, string verificationUrl, string userCode, string? qrPayload = null)
    {
        _titleLbl.Text = L.F("tracking.connect_provider", providerName);
        _urlLbl.Text = verificationUrl;
        _codeLbl.Text = userCode;
        _statusLbl.Text = L.T("tracking.waiting_approval");
        RenderQr(string.IsNullOrWhiteSpace(qrPayload) ? verificationUrl : qrPayload!);
    }

    public void SetStatus(string statusText)
    {
        _statusLbl.Text = statusText;
    }

    public void Close(bool notifyCancel)
    {
        if (!_isOpen && !Visibility) return;
        _isOpen = false;
        _cancelBtn.Focusable = false;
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

    private void RenderQr(string payload)
    {
        try
        {
            var rgba = QrCodeEncoder.RenderRgba(payload, QrPixelSize, quietZoneModules: 2);
            using var pb = new PixelBuffer((uint)QrPixelSize, (uint)QrPixelSize, PixelFormat.RGBA8888);
            IntPtr dstPtr = pb.GetBuffer();
            if (dstPtr == IntPtr.Zero) return;

            Marshal.Copy(rgba, 0, dstPtr, rgba.Length);
            var nextPixelData = PixelBuffer.Convert(pb);
            var nextImageUrl = nextPixelData.GenerateUrl();

            _qrImageView.ResourceUrl = nextImageUrl.ToString();
            _qrImageView.Show();
            _qrPlaceholderLbl.Hide();

            var prevUrl = _qrImageUrl;
            var prevData = _qrPixelData;
            _qrImageUrl = nextImageUrl;
            _qrPixelData = nextPixelData;

            prevUrl?.Dispose();
            prevData?.Dispose();
        }
        catch
        {
            _qrImageView.Hide();
            _qrPlaceholderLbl.Text = "Use o código\nao lado";
            _qrPlaceholderLbl.Show();
        }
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
