using Nuvio.Tizen.Core.Utils;
using Tizen.NUI;
using Tizen.NUI.BaseComponents;

namespace Nuvio.Tizen.Poc.UI;

/// <summary>
/// Horizontal windowed-scroll row for DALi TV D-Pad navigation:
/// keeps the row stationary while moving across visible cards, then smoothly slides
/// with left/right edge peeking cards once reaching the edge of the visible window.
/// </summary>
public sealed class NuvioScrollRow : View
{
    private readonly View _track;
    private readonly List<View> _items = new();
    private readonly float _itemWidth;
    private readonly float _gap;
    private readonly float _paddingLeft;
    private Animation? _scrollAnim;
    private float _lastTargetX = float.NaN;
    private float _targetScrollOffset;

    public int FocusedIndex { get; private set; }
    public float TargetScrollOffset => _targetScrollOffset;
    public float ItemWidth => _itemWidth;
    public float Gap => _gap;
    public float PaddingLeft => _paddingLeft;
    public IReadOnlyList<View> Items => _items;
    public View? FirstItem => _items.Count > 0 ? _items[0] : null;
    public View? LastFocusedItem => _items.Count > 0
        ? _items[Math.Clamp(FocusedIndex, 0, _items.Count - 1)]
        : null;

    public event Action<int, float>? Scrolled;

    public NuvioScrollRow(float viewportWidth, float viewportHeight, float itemWidth, float gap = 18f, float paddingLeft = 6f, float paddingTop = 8f, bool clipToBounds = false)
    {
        _itemWidth = itemWidth;
        _gap = gap;
        _paddingLeft = paddingLeft;

        Size = new Size(viewportWidth, viewportHeight);
        ClippingMode = clipToBounds ? ClippingModeType.ClipToBoundingBox : ClippingModeType.Disabled;
        BackgroundColor = Color.Transparent;

        _track = new View
        {
            Position = new Position(paddingLeft, paddingTop),
            Size = new Size(viewportWidth, Math.Max(40f, viewportHeight - paddingTop)),
            BackgroundColor = Color.Transparent
        };
        base.Add(_track);
    }

    public void ClearItems()
    {
        foreach (var item in _items)
        {
            item.Unparent();
            item.Dispose();
        }
        _items.Clear();
        FocusedIndex = 0;
        _targetScrollOffset = 0f;
        _lastTargetX = _paddingLeft;
        _track.PositionX = _paddingLeft;
        _track.SizeWidth = SizeWidth;
    }

    public void AddItem(View item)
    {
        int idx = _items.Count;
        float x = idx * (_itemWidth + _gap);
        item.Position = new Position(x, 0f);
        _items.Add(item);
        _track.SizeWidth = Math.Max(SizeWidth, x + _itemWidth + 40f);
        _track.Add(item);

        if (idx > 0)
        {
            _items[idx - 1].RightFocusableView = item;
            item.LeftFocusableView = _items[idx - 1];
        }
        // Trava o foco no último item da fileira para nunca pular para outro catálogo ao apertar Direita no final
        item.RightFocusableView = item;
        item.KeyEvent += (_, e) =>
        {
            if (e.Key.State == Key.StateType.Down &&
                string.Equals(e.Key.KeyPressedName, "Right", StringComparison.OrdinalIgnoreCase) &&
                idx == _items.Count - 1)
            {
                return true;
            }
            return false;
        };

        item.FocusGained += (_, _) => OnItemFocused(idx);
    }

    public void BindLeftExitView(View? leftExit)
    {
        if (_items.Count > 0)
        {
            _items[0].LeftFocusableView = leftExit;
        }
    }

    public void BindVerticalNeighbors(View? upTarget, View? downTarget)
    {
        foreach (var item in _items)
        {
            item.UpFocusableView = upTarget;
            item.DownFocusableView = downTarget ?? item;
        }
    }

    public (int First, int Last) GetVisibleCardRange(float minVisiblePx = 1f) =>
        RowScrollWindowMath.ComputeVisibleCardRange(_targetScrollOffset, _items.Count, SizeWidth, _itemWidth, _gap, _paddingLeft, minVisiblePx);

    public void ScrollToIndex(int index, bool animate = true)
    {
        if (index < 0 || index >= _items.Count) return;
        FocusedIndex = index;
        float nextScroll = RowScrollWindowMath.ComputeWindowedScrollOffset(
            index,
            _items.Count,
            _targetScrollOffset,
            SizeWidth,
            _itemWidth,
            _gap,
            _paddingLeft);
        _targetScrollOffset = nextScroll;
        float targetX = _paddingLeft - nextScroll;
        if (!animate)
        {
            _lastTargetX = targetX;
            _scrollAnim?.Stop();
            _track.PositionX = targetX;
            Scrolled?.Invoke(index, nextScroll);
            return;
        }
        AnimateTrackX(targetX);
        Scrolled?.Invoke(index, nextScroll);
    }

    private void OnItemFocused(int index)
    {
        ScrollToIndex(index, animate: true);
    }

    private void AnimateTrackX(float targetX)
    {
        if (!float.IsNaN(_lastTargetX) && Math.Abs(targetX - _lastTargetX) < 0.5f) return;
        _lastTargetX = targetX;
        try
        {
            if (_scrollAnim is null)
            {
                _scrollAnim = new Animation(360)
                {
                    DefaultAlphaFunction = new AlphaFunction(new Vector2(0.22f, 0.90f), new Vector2(0.30f, 1.0f))
                };
            }
            else
            {
                _scrollAnim.Stop();
                _scrollAnim.Clear();
            }
            _scrollAnim.AnimateTo(_track, "PositionX", targetX);
            _scrollAnim.Play();
        }
        catch
        {
            _track.PositionX = targetX;
        }
    }
}

/// <summary>
/// Vertical scrolling container that keeps the currently focused child row/item comfortably inside the viewport.
/// </summary>
public sealed class NuvioVerticalList : View
{
    private readonly View _track;
    private readonly List<(View View, float TopY, float Height)> _entries = new();
    private readonly float _gap;
    private float _nextY;
    private Animation? _scrollAnim;
    private float _lastTargetY = float.NaN;

    public int FocusedIndex { get; private set; }
    public int Count => _entries.Count;
    public float DefaultTopPadding { get; set; } = 24f;
    public float FirstRowTopPadding { get; set; } = 24f;
    public bool CenterFocusedRow { get; set; }

    public NuvioVerticalList(float width, float height, float gap = 14f)
    {
        _gap = gap;
        Size = new Size(width, height);
        ClippingMode = ClippingModeType.ClipToBoundingBox;
        BackgroundColor = Color.Transparent;

        _track = new View
        {
            Position = new Position(0, 0),
            Size = new Size(width, height),
            BackgroundColor = Color.Transparent
        };
        base.Add(_track);
    }

    public void ClearEntries()
    {
        foreach (var e in _entries)
        {
            e.View.Unparent();
            e.View.Dispose();
        }
        _entries.Clear();
        _nextY = 0f;
        FocusedIndex = 0;
        _lastTargetY = 0f;
        _track.PositionY = 0f;
        _track.SizeHeight = SizeHeight;
    }

    public void AddEntry(View view, float height, params View[] focusObservedChildren)
    {
        int idx = _entries.Count;
        float topY = _nextY;
        view.Position = new Position(0f, topY);
        _entries.Add((view, topY, height));
        _nextY += height + _gap;
        _track.SizeHeight = Math.Max(SizeHeight, _nextY + 24f);
        _track.Add(view);

        var targets = focusObservedChildren.Length > 0 ? focusObservedChildren : new[] { view };
        foreach (var target in targets)
        {
            target.FocusGained += (_, _) => ScrollToIndex(idx);
        }
    }

    public void ScrollToIndex(int index, float? topPadding = null, bool animate = true)
    {
        if (index < 0 || index >= _entries.Count) return;
        FocusedIndex = index;

        var entry = _entries[index];
        // Lift active row above neighboring rows so its Nuvio TV drop shadow never draws under the next section!
        entry.View.RaiseToTop();

        float effectivePad = topPadding ?? (index == 0
            ? FirstRowTopPadding
            : (CenterFocusedRow
                ? Math.Max(24f, (SizeHeight - entry.Height) * 0.5f)
                : DefaultTopPadding));
        float totalHeight = _nextY;
        float maxScroll = Math.Max(0f, totalHeight - SizeHeight);
        float desiredTop = Math.Max(0f, entry.TopY - effectivePad);
        float targetY = -Math.Min(desiredTop, maxScroll);
        if (!animate)
        {
            _lastTargetY = targetY;
            _scrollAnim?.Stop();
            _track.PositionY = targetY;
            return;
        }
        AnimateTrackY(targetY);
    }

    public void ScrollToY(float rawScrollY, bool animate = true)
    {
        float totalHeight = _nextY;
        float maxScroll = Math.Max(0f, totalHeight - SizeHeight);
        float targetY = -Math.Clamp(rawScrollY, 0f, maxScroll);
        if (!animate)
        {
            _lastTargetY = targetY;
            _scrollAnim?.Stop();
            _track.PositionY = targetY;
            return;
        }
        AnimateTrackY(targetY);
    }

    private void AnimateTrackY(float targetY)
    {
        if (!float.IsNaN(_lastTargetY) && Math.Abs(targetY - _lastTargetY) < 0.5f) return;
        _lastTargetY = targetY;
        try
        {
            if (_scrollAnim is null)
            {
                _scrollAnim = new Animation(460)
                {
                    DefaultAlphaFunction = new AlphaFunction(new Vector2(0.25f, 0.85f), new Vector2(0.25f, 1.0f))
                };
            }
            else
            {
                _scrollAnim.Stop();
                _scrollAnim.Clear();
            }
            _scrollAnim.AnimateTo(_track, "PositionY", targetY);
            _scrollAnim.Play();
        }
        catch
        {
            _track.PositionY = targetY;
        }
    }
}
