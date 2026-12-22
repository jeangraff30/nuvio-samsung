using System.Runtime.InteropServices;
using Nuvio.Tizen.Core.Localization;
using Nuvio.Tizen.Core.Models;
using Nuvio.Tizen.Core.Utils;
using Nuvio.Tizen.Poc.Theme;
using Nuvio.Tizen.Poc.UI.Player;
using Tizen.NUI;
using Tizen.NUI.BaseComponents;

namespace Nuvio.Tizen.Poc.UI;

/// <summary>
/// Nuvio TV-style onboarding login screen displayed on startup when no Nuvio account is signed in:
/// - Tilted editorial poster wall across the full screen with left-to-right cinema dark scrim
/// - Bold Nuvio TV headline + real offline-generated scannable QR Code card + short TV pairing code
/// - Two stacked transparent-until-focused Nuvio TV pill buttons (zero IP/LAN connection options)
/// </summary>
public sealed class WelcomeLoginChoiceOverlay : View
{
    private const int QrPixelSize = 264;

    private static readonly string[] FallbackTileColors =
    {
        "#1E293B", "#312E81", "#3B0764", "#4C1D95",
        "#1E3A5F", "#0F3D3E", "#3F1D2B", "#2C2C34",
        "#1F2937", "#3730A3", "#4A1D4A", "#164E63"
    };

    private readonly PosterImageCache _imageCache;
    private readonly List<ImageView> _wallPosterViews = new();
    private readonly ImageView _qrImageView;
    private readonly TextLabel _qrPlaceholderLabel;
    private readonly TextLabel _instructionsLabel;
    private readonly TextLabel _statusLabel;
    private readonly NuvioFocusableCard _refreshCodeBtn;
    private readonly NuvioFocusableCard _guestBtn;

    private PixelData? _qrPixelData;
    private ImageUrl? _qrImageUrl;
    private string? _lastQrPayload;
    private bool _isClosing;
    private bool _posterWallPopulatedFromNetwork;

    public event Action? StartTvCodeRequested;
    public event Action? ContinueAsGuestRequested;

    public WelcomeLoginChoiceOverlay(string resDir, PosterImageCache imageCache)
    {
        _imageCache = imageCache;

        Size = new Size(NuvioThemeTokens.ViewportWidth, NuvioThemeTokens.ViewportHeight);
        Position = new Position(0, 0);
        BackgroundColor = NuvioThemeTokens.FromHex("#070709");
        ClippingMode = ClippingModeType.ClipToBoundingBox;

        // 1. Tilted Nuvio TV poster mosaic wall
        BuildPosterWall();

        // 2. Cinema dark scrims (deep left + soft bottom-left for crisp readability, vibrant posters on the right)
        Add(PlayerVisualHelper.CreateHorizontalGradient(
            0f, 0f, 1520f, NuvioThemeTokens.ViewportHeight,
            (0.00f, NuvioThemeTokens.FromHex("#060608", 0.98f)),
            (0.32f, NuvioThemeTokens.FromHex("#060608", 0.92f)),
            (0.54f, NuvioThemeTokens.FromHex("#060608", 0.62f)),
            (0.76f, NuvioThemeTokens.FromHex("#060608", 0.22f)),
            (1.00f, Color.Transparent)));

        Add(PlayerVisualHelper.CreateVerticalGradient(
            0f, 540f, 1220f, 540f,
            (0.00f, Color.Transparent),
            (0.45f, NuvioThemeTokens.FromHex("#060608", 0.55f)),
            (1.00f, NuvioThemeTokens.FromHex("#060608", 0.92f))));

        // 3. Brand wordmark (top-left above headline, Nuvio TV style)
        const float leftX = 124f;
        var wordmarkPath = System.IO.Path.Combine(resDir, "images", "app_logo_wordmark.png");
        if (File.Exists(wordmarkPath))
        {
            Add(new ImageView
            {
                Position = new Position(leftX, 200f),
                Size = new Size(216f, 62f),
                ResourceUrl = wordmarkPath,
                FittingMode = FittingModeType.ShrinkToFit
            });
        }
        else
        {
            var brandLbl = new TextLabel
            {
                Position = new Position(leftX, 200f),
                Size = new Size(340f, 62f),
                Text = "nuvio tv",
                FontFamily = NuvioThemeTokens.PrimaryFontFamily,
                PixelSize = 48f,
                TextColor = Color.White,
                VerticalAlignment = VerticalAlignment.Center
            };
            NuvioUiComponents.ApplyFontWeight(brandLbl, "bold");
            Add(brandLbl);
        }

        // 4. Bold Nuvio TV Hero Headline
        var headlineLabel = new TextLabel
        {
            Position = new Position(leftX, 286f),
            Size = new Size(800f, 240f),
            Text = L.T("welcome.headline"),
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 60f,
            TextColor = Color.White,
            MultiLine = true,
            VerticalAlignment = VerticalAlignment.Top
        };
        NuvioUiComponents.ApplyFontWeight(headlineLabel, "bold");
        Add(headlineLabel);

        // 5. Rounded white QR Code Card (bottom-left, matching Nuvio TV proportions)
        const float qrCardSize = 280f;
        const float qrBlockY = 574f;

        var qrCard = new View
        {
            Position = new Position(leftX, qrBlockY),
            Size = new Size(qrCardSize, qrCardSize),
            BackgroundColor = Color.White
        };
        NuvioUiComponents.ApplyRoundedCorners(qrCard, 26f);
        NuvioUiComponents.ApplyDepthShadow(qrCard, 44f, 0.65f, 18f, -2f);

        _qrImageView = new ImageView
        {
            Position = new Position(8f, 8f),
            Size = new Size(QrPixelSize, QrPixelSize),
            FittingMode = FittingModeType.ScaleToFill,
            PreMultipliedAlpha = true,
            SynchronousLoading = true
        };
        _qrImageView.Hide();
        qrCard.Add(_qrImageView);

        _qrPlaceholderLabel = new TextLabel
        {
            Position = new Position(24f, 24f),
            Size = new Size(qrCardSize - 48f, qrCardSize - 48f),
            Text = L.T("welcome.generating_qr"),
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 23f,
            TextColor = NuvioThemeTokens.FromHex("#2C2C2E"),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            MultiLine = true
        };
        NuvioUiComponents.ApplyFontWeight(_qrPlaceholderLabel, "semibold");
        qrCard.Add(_qrPlaceholderLabel);
        Add(qrCard);

        // 6. Right of QR Code: Title + Instructions with bold host/code + 2 stacked transparent-until-focused Nuvio TV buttons
        const float infoX = leftX + qrCardSize + 36f;

        var subTitleLabel = new TextLabel
        {
            Position = new Position(infoX, qrBlockY + 2f),
            Size = new Size(460f, 82f),
            Text = L.T("welcome.sign_in_title"),
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 33f,
            TextColor = Color.White,
            MultiLine = true,
            VerticalAlignment = VerticalAlignment.Top
        };
        NuvioUiComponents.ApplyFontWeight(subTitleLabel, "bold");
        Add(subTitleLabel);

        _instructionsLabel = new TextLabel
        {
            Position = new Position(infoX, qrBlockY + 92f),
            Size = new Size(470f, 88f),
            Text = L.T("welcome.preparing_qr"),
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 22f,
            TextColor = new Color(1f, 1f, 1f, 0.88f),
            MultiLine = true,
            EnableMarkup = true,
            VerticalAlignment = VerticalAlignment.Top
        };
        Add(_instructionsLabel);

        // Two stacked buttons (one under the other), transparent when unfocused, solid white pill when focused (Nuvio TV style)
        const float btnW = 316f;
        const float btnH = 54f;
        _refreshCodeBtn = CreateNuvioTransparentPillButton(infoX - 20f, qrBlockY + 184f, btnW, btnH, L.T("welcome.generate_new_code"));
        _refreshCodeBtn.Activated += (_, _) => StartTvCodeRequested?.Invoke();
        Add(_refreshCodeBtn);

        _guestBtn = CreateNuvioTransparentPillButton(infoX - 20f, qrBlockY + 244f, btnW, btnH, L.T("welcome.continue_guest"));
        _guestBtn.Activated += (_, _) => Dismiss(() => ContinueAsGuestRequested?.Invoke());
        Add(_guestBtn);

        _statusLabel = new TextLabel
        {
            Position = new Position(leftX, qrBlockY + qrCardSize + 26f),
            Size = new Size(760f, 30f),
            Text = string.Empty,
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 18f,
            TextColor = new Color(1f, 1f, 1f, 0.58f),
            Ellipsis = true,
            VerticalAlignment = VerticalAlignment.Center
        };
        Add(_statusLabel);

        _refreshCodeBtn.LeftFocusableView = _refreshCodeBtn;
        _refreshCodeBtn.RightFocusableView = _refreshCodeBtn;
        _refreshCodeBtn.UpFocusableView = _refreshCodeBtn;
        _refreshCodeBtn.DownFocusableView = _guestBtn;

        _guestBtn.LeftFocusableView = _guestBtn;
        _guestBtn.RightFocusableView = _guestBtn;
        _guestBtn.UpFocusableView = _refreshCodeBtn;
        _guestBtn.DownFocusableView = _guestBtn;

        foreach (var btn in new[] { _refreshCodeBtn, _guestBtn })
        {
            btn.KeyEvent += (_, e) => e.Key.State == Key.StateType.Down && e.Key.KeyPressedName is "Left" or "Right";
        }

        SetButtonsFocusable(false);
        Hide();
    }

    private static NuvioFocusableCard CreateNuvioTransparentPillButton(
        float x,
        float y,
        float width,
        float height,
        string text)
    {
        var btn = new NuvioFocusableCard(
            width: width,
            height: height,
            normalBackground: Color.Transparent,
            focusedBackground: NuvioThemeTokens.Accent,
            focusRingColor: Color.Transparent,
            cornerRadius: height / 2f,
            focusedScale: 1.04f,
            borderless: true,
            enableDepthShadow: false)
        {
            Position = new Position(x, y)
        };

        var lbl = new TextLabel
        {
            Position = new Position(20f, 0f),
            Size = new Size(width - 40f, height),
            Text = text,
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 23f,
            TextColor = new Color(1f, 1f, 1f, 0.94f),
            HorizontalAlignment = HorizontalAlignment.Begin,
            VerticalAlignment = VerticalAlignment.Center,
            Ellipsis = true
        };
        NuvioUiComponents.ApplyFontWeight(lbl, "semibold");
        btn.Add(lbl);

        btn.FocusGained += (_, _) =>
        {
            lbl.TextColor = Color.Black;
            lbl.HorizontalAlignment = HorizontalAlignment.Center;
            NuvioUiComponents.ApplyDepthShadow(btn, 28f, 0.45f, 12f, -2f);
        };
        btn.FocusLost += (_, _) =>
        {
            lbl.TextColor = new Color(1f, 1f, 1f, 0.94f);
            lbl.HorizontalAlignment = HorizontalAlignment.Begin;
            try { btn.BoxShadow = new Shadow(); } catch { }
        };

        return btn;
    }

    private void BuildPosterWall()
    {
        const int rows = 4;
        const int cols = 9;
        const float cardW = 216f;
        const float cardH = 310f;
        const float gapX = 20f;
        const float gapY = 20f;

        var wall = new View
        {
            Position = new Position(-40f, -150f),
            Size = new Size(2240f, 1440f),
            PivotPoint = global::Tizen.NUI.PivotPoint.Center,
            ParentOrigin = global::Tizen.NUI.ParentOrigin.TopLeft,
            PositionUsesPivotPoint = false,
            Orientation = new Rotation(new Radian(-5.2f * MathF.PI / 180f), PositionAxis.Z),
            Opacity = 0.88f
        };

        int idx = 0;
        for (int r = 0; r < rows; r++)
        {
            float rowOffsetX = (r % 2 == 0) ? 0f : 72f;
            float y = r * (cardH + gapY);

            for (int c = 0; c < cols; c++)
            {
                float x = rowOffsetX + c * (cardW + gapX);
                var tile = new View
                {
                    Position = new Position(x, y),
                    Size = new Size(cardW, cardH),
                    BackgroundColor = NuvioThemeTokens.FromHex(FallbackTileColors[idx % FallbackTileColors.Length]),
                    BorderlineWidth = 1f,
                    BorderlineColor = new Color(1f, 1f, 1f, 0.07f),
                    ClippingMode = ClippingModeType.ClipToBoundingBox
                };
                NuvioUiComponents.ApplyRoundedCorners(tile, 22f);

                var img = new ImageView
                {
                    Position = new Position(0f, 0f),
                    Size = new Size(cardW, cardH),
                    FittingMode = FittingModeType.ScaleToFill
                };
                NuvioUiComponents.ApplyRoundedCorners(img, 22f);
                tile.Add(img);
                wall.Add(tile);
                _wallPosterViews.Add(img);
                idx++;
            }
        }

        Add(wall);
    }

    private void PopulatePosterWall(IReadOnlyList<string>? remotePosterUrls = null, bool fadeInOnLoad = false)
    {
        // 1. Prefer real catalog poster URLs when available (works on first login with zero disk cache!)
        if (remotePosterUrls is { Count: > 0 })
        {
            _posterWallPopulatedFromNetwork = true;
            for (int i = 0; i < _wallPosterViews.Count; i++)
            {
                var url = remotePosterUrls[i % remotePosterUrls.Count];
                _imageCache.LoadInto(
                    _wallPosterViews[i],
                    url,
                    isBackdrop: false,
                    desiredWidth: 216,
                    desiredHeight: 310,
                    clearBeforeLoad: false,
                    fadeInOnLoad: fadeInOnLoad);
            }
            return;
        }

        // 2. Instant 0ms fallback from already-indexed disk cache
        var cached = _imageCache.GetCachedPosterPaths(_wallPosterViews.Count);
        if (cached.Count == 0) return;

        for (int i = 0; i < _wallPosterViews.Count; i++)
        {
            var path = cached[i % cached.Count];
            if (!string.Equals(_wallPosterViews[i].ResourceUrl, path, StringComparison.Ordinal))
            {
                _wallPosterViews[i].ResourceUrl = path;
            }
        }
    }

    /// <summary>Updates the tilted poster wall with live catalog poster URLs (e.g. Cinemeta on first login).</summary>
    public void UpdatePosterWallFromUrls(IReadOnlyList<string> posterUrls)
    {
        if (posterUrls is null || posterUrls.Count == 0) return;
        if (_posterWallPopulatedFromNetwork) return;
        PopulatePosterWall(posterUrls, fadeInOnLoad: true);
    }

    public void Open(IReadOnlyList<string>? posterUrls = null)
    {
        _isClosing = false;
        _posterWallPopulatedFromNetwork = false;
        PopulatePosterWall(posterUrls, fadeInOnLoad: false);
        SetButtonsFocusable(true);
        Show();
        Opacity = 1f;
        EnsureFocus();
    }

    public void Dismiss(Action? onFinished = null)
    {
        if (!Visibility || _isClosing) return;
        _isClosing = true;
        SetButtonsFocusable(false);
        Hide();
        Opacity = 1f;
        _isClosing = false;
        onFinished?.Invoke();
    }

    private void SetButtonsFocusable(bool enabled)
    {
        _refreshCodeBtn.Focusable = enabled;
        _guestBtn.Focusable = enabled;
    }

    public void EnsureFocus()
    {
        if (!Visibility || _isClosing) return;
        var current = FocusManager.Instance.GetCurrentFocusView();
        if (ReferenceEquals(current, _refreshCodeBtn) || ReferenceEquals(current, _guestBtn))
        {
            return;
        }
        FocusManager.Instance.SetCurrentFocusView(_refreshCodeBtn);
    }

    public void UpdateLoginState(DeviceLoginSession? pending, string? status)
    {
        if (!Visibility) return;

        if (pending is not null)
        {
            string qrTarget = !string.IsNullOrWhiteSpace(pending.VerificationUriComplete)
                ? pending.VerificationUriComplete
                : pending.VerificationUri;

            string displayHost = FormatDisplayHost(pending.VerificationUri);
            string escapedHost = EscapeMarkup(displayHost);
            string escapedCode = EscapeMarkup(pending.UserCode);

            _instructionsLabel.Text =
                $"Use a câmera do seu telefone ou tablet. Ou acesse <b>{escapedHost}</b> e insira o código <b>{escapedCode}</b>.";

            _statusLabel.Text = string.IsNullOrWhiteSpace(status)
                ? "Aguardando aprovação no celular..."
                : status;

            RenderQrCode(qrTarget);
        }
        else if (!string.IsNullOrWhiteSpace(status))
        {
            _qrImageView.Hide();
            _qrPlaceholderLabel.Text = status.Contains("Falha", StringComparison.OrdinalIgnoreCase)
                ? "Código\nindisponível"
                : "Gerando\nQR Code...";
            _qrPlaceholderLabel.Show();
            _instructionsLabel.Text = EscapeMarkup(status);
            _statusLabel.Text = "Pressione 'Gerar novo código' para tentar novamente.";
        }
    }

    private void RenderQrCode(string payload)
    {
        if (string.IsNullOrWhiteSpace(payload)) return;
        if (string.Equals(_lastQrPayload, payload, StringComparison.Ordinal) && _qrImageView.Visibility)
        {
            return;
        }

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
            _qrPlaceholderLabel.Hide();

            var prevUrl = _qrImageUrl;
            var prevData = _qrPixelData;
            _qrImageUrl = nextImageUrl;
            _qrPixelData = nextPixelData;
            _lastQrPayload = payload;

            prevUrl?.Dispose();
            prevData?.Dispose();
        }
        catch
        {
            _qrImageView.Hide();
            _qrPlaceholderLabel.Text = "Use o código\nao lado";
            _qrPlaceholderLabel.Show();
        }
    }

    private static string FormatDisplayHost(string? uri)
    {
        if (string.IsNullOrWhiteSpace(uri)) return "nuvio.tv/link";
        if (Uri.TryCreate(uri.Trim(), UriKind.Absolute, out var parsed))
        {
            var path = parsed.AbsolutePath?.TrimEnd('/') ?? string.Empty;
            return string.IsNullOrEmpty(path) ? parsed.Host : $"{parsed.Host}{path}";
        }
        return uri.Replace("https://", string.Empty, StringComparison.OrdinalIgnoreCase)
                  .Replace("http://", string.Empty, StringComparison.OrdinalIgnoreCase)
                  .TrimEnd('/');
    }

    private static string EscapeMarkup(string text)
    {
        return text
            .Replace("&", "&amp;", StringComparison.Ordinal)
            .Replace("<", "&lt;", StringComparison.Ordinal)
            .Replace(">", "&gt;", StringComparison.Ordinal);
    }
}
