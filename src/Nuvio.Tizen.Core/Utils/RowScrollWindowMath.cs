namespace Nuvio.Tizen.Core.Utils;

/// <summary>
/// Matemática pura da rolagem horizontal por janela visível (estilo Nuvio TV / tvOS):
/// - Mantém a fileira parada enquanto o foco percorre os cards visíveis (ex.: cards 1..5);
/// - A partir do último card inteiro à direita (ex.: card 6), desliza suavemente mantendo
///   sempre um card parcialmente visível (peek) na borda direita e, após avançar, também na esquerda;
/// - Calcula a janela exata de cards visíveis para carregar texturas sob demanda com fade-in
///   e liberar texturas fora da tela para economizar RAM;
/// - Detecta se o card focado (já ampliado pelo scale) está embaixo do título da fileira para
///   elevar o título suavemente e evitar sobreposição.
/// </summary>
public static class RowScrollWindowMath
{
    public static float ComputeMaxScroll(int itemCount, float viewportWidth, float itemWidth, float gap, float paddingLeft)
    {
        if (itemCount <= 1 || viewportWidth <= 0f || itemWidth <= 0f) return 0f;
        float step = itemWidth + gap;
        float totalContentWidth = paddingLeft + (itemCount - 1) * step + itemWidth + paddingLeft;
        return Math.Max(0f, totalContentWidth - viewportWidth);
    }

    public static float ComputeWindowedScrollOffset(
        int focusedIndex,
        int itemCount,
        float currentScroll,
        float viewportWidth,
        float itemWidth,
        float gap,
        float paddingLeft)
    {
        if (itemCount <= 1 || focusedIndex <= 0) return 0f;

        float step = itemWidth + gap;
        float maxScroll = ComputeMaxScroll(itemCount, viewportWidth, itemWidth, gap, paddingLeft);
        if (maxScroll <= 0.5f) return 0f;

        if (focusedIndex >= itemCount - 1)
        {
            return maxScroll;
        }

        float clampedCur = Math.Clamp(currentScroll, 0f, maxScroll);
        float itemLeftDoc = paddingLeft + focusedIndex * step;
        float itemRightDoc = itemLeftDoc + itemWidth;

        // Janela visível completa: mantém a fileira parada enquanto o foco percorre todos os cards inteiros
        // na tela (em 1920px com paddingLeft=88, card=262, gap=34 -> 6 cards inteiros 1..6 + 7º parcial na borda).
        // Só desliza ao avançar para além do último card visível (ex.: card 7 em diante), revelando peek à esquerda e à direita.
        float rightGuard = Math.Max(paddingLeft + itemWidth, viewportWidth - paddingLeft);
        float leftGuard = paddingLeft;

        float screenLeft = itemLeftDoc - clampedCur;
        float screenRight = itemRightDoc - clampedCur;

        if (screenRight > rightGuard)
        {
            float desired = itemRightDoc - rightGuard;
            return Math.Clamp(desired, 0f, maxScroll);
        }

        if (clampedCur > 0.5f && screenLeft < leftGuard)
        {
            float desired = itemLeftDoc - leftGuard;
            return Math.Clamp(desired, 0f, maxScroll);
        }

        return clampedCur;
    }

    /// <summary>
    /// Retorna o intervalo inclusivo [First, Last] de cards atualmente visíveis na viewport.
    /// Quando <paramref name="minVisiblePx"/> > 0, cards com menos pixels visíveis na borda
    /// ficam fora da janela (ex.: o card parcial cinza recém-chegado na borda direita até entrar em tela).
    /// </summary>
    public static (int First, int Last) ComputeVisibleCardRange(
        float scrollOffset,
        int itemCount,
        float viewportWidth,
        float itemWidth,
        float gap,
        float paddingLeft,
        float minVisiblePx = 1f)
    {
        if (itemCount <= 0 || viewportWidth <= 0f || itemWidth <= 0f) return (-1, -1);

        float step = itemWidth + gap;
        float clampedScroll = Math.Max(0f, scrollOffset);
        int first = -1;
        int last = -1;

        for (int i = 0; i < itemCount; i++)
        {
            float left = paddingLeft + i * step - clampedScroll;
            float right = left + itemWidth;
            float visibleWidth = Math.Min(right, viewportWidth) - Math.Max(left, 0f);
            if (visibleWidth >= minVisiblePx)
            {
                if (first < 0) first = i;
                last = i;
            }
        }

        return (first, last);
    }

    /// <summary>
    /// Retorna true quando o card focado (considerando a ampliação pelo focusScale) está posicionado
    /// horizontalmente embaixo do texto do título da fileira.
    /// </summary>
    public static bool IsFocusedCardUnderHeader(
        int focusedIndex,
        float scrollOffset,
        float paddingLeft,
        float itemWidth,
        float gap,
        float focusScale,
        float headerTextWidth)
    {
        if (focusedIndex < 0 || headerTextWidth <= 0f) return false;
        float step = itemWidth + gap;
        float scaleExtra = Math.Max(0f, itemWidth * (focusScale - 1f) * 0.5f);
        float cardVisualLeft = paddingLeft + focusedIndex * step - Math.Max(0f, scrollOffset) - scaleExtra;
        float headerRight = paddingLeft + headerTextWidth + 18f;
        return cardVisualLeft < headerRight;
    }
}
