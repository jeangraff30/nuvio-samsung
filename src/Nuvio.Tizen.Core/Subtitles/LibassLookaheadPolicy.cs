namespace Nuvio.Tizen.Core.Subtitles;

/// <summary>
/// Política pura de sincronismo PTS, lookahead e descarte seguro para o pipeline libass.
/// Regras:
/// 1) Pré-render antecipado de cortes de cena enquanto a CPU está ociosa;
/// 2) Cadência adaptativa para 2 workers paralelos durante rolagem/animação pesada;
/// 3) NUNCA apaga/descarta legenda durante cadeia contínua de eventos frame-a-frame (42ms):
///    só oculta/expira quando o relógio realmente ultrapassa o fim contíguo (lacuna vazia real).
/// </summary>
public static class LibassLookaheadPolicy
{
    public const int MaxQueuedFrames = 6;
    public const long MaxQueuedBytes = 18L * 1024 * 1024;
    public const long ScenePreRenderWindowMs = 1400;
    public const long PresentEarlyToleranceMs = 18;
    public const long EmptyGapGraceMs = 24;

    /// <summary>
    /// Retorna true SOMENTE quando o bloco contíguo de eventos terminou de verdade (lacuna vazia),
    /// evitando apagar ou piscar typesetting frame-a-frame de 42ms (ex.: rolagem de celular).
    /// </summary>
    public static bool IsContiguousBlockEnded(
        long livePtsMs,
        bool hasImage,
        long contiguousEndMs)
    {
        if (!hasImage) return false;
        return contiguousEndMs > 0 && livePtsMs >= contiguousEndMs + EmptyGapGraceMs;
    }

    /// <summary>
    /// Calcula o espaçamento ideal (ms) entre frames consecutivos no lookahead para 2 workers paralelos,
    /// equilibrando fluidez (até 25 FPS) e orçamento real de CPU sem acumular atraso.
    /// </summary>
    public static long ComputeAnimationStepMs(double emaRenderMs, int workerCount)
    {
        double parallelDivisor = workerCount >= 2 ? 1.85 : 1.0;
        double sustainable = emaRenderMs / parallelDivisor;
        long step = (long)Math.Ceiling(sustainable);
        return Math.Clamp(step, 40L, 140L);
    }

    /// <summary>
    /// Calcula até quantos milissegundos à frente do relógio atual vale pré-renderizar durante animação ativa.
    /// </summary>
    public static long ComputeLookaheadHorizonMs(double emaRenderMs)
    {
        if (emaRenderMs <= 25.0) return 180L;
        return Math.Clamp((long)Math.Round(emaRenderMs * 3.0), 220L, 1150L);
    }

    /// <summary>
    /// Escolhe o timestamp inicial de recuperação quando não há frame pronto na fila cobrindo livePtsMs.
    /// Só salta além do fim se o bloco contíguo inteiro estiver acabando (lacuna real), nunca em degraus
    /// de 42ms de typesetting frame-a-frame.
    /// </summary>
    public static long ComputeCatchUpTargetPts(
        long livePtsMs,
        double emaRenderMs,
        long contiguousEndMs)
    {
        long leadMs = emaRenderMs > 25.0
            ? Math.Clamp((long)Math.Round(emaRenderMs * 0.85), 24L, 260L)
            : 16L;

        long target = livePtsMs + leadMs;

        if (contiguousEndMs > livePtsMs && target >= contiguousEndMs)
        {
            return contiguousEndMs + 10;
        }

        return target;
    }

    /// <summary>
    /// Ajusta um timestamp futuro de lookahead para pousar exatamente após fronteiras de cena/bloco
    /// em vez de atravessá-las no meio.
    /// </summary>
    public static long SnapToSceneBoundary(
        long candidatePtsMs,
        long prevScheduledPtsMs,
        long contiguousEndMs,
        long nextStartMs)
    {
        long snapped = candidatePtsMs;

        if (nextStartMs > prevScheduledPtsMs && nextStartMs < snapped)
        {
            snapped = nextStartMs + 10;
        }
        if (contiguousEndMs > prevScheduledPtsMs && contiguousEndMs < snapped)
        {
            long afterEnd = contiguousEndMs + 10;
            if (afterEnd < snapped)
            {
                snapped = afterEnd;
            }
        }

        return snapped;
    }
}
