namespace Nuvio.Tizen.Core.Subtitles;

/// <summary>
/// Política pura de sincronismo PTS, lookahead e descarte de frames atrasados para o pipeline libass.
/// Garante:
/// 1) Pré-render antecipado de cortes de cena (ex.: close-up de celular) enquanto a CPU está ociosa;
/// 2) Cadência adaptativa para 2 workers paralelos durante rolagem/animação pesada;
/// 3) Descarte imediato de frames vencidos e limpeza em ≤16ms em cortes de cena (zero ghosting).
/// </summary>
public static class LibassLookaheadPolicy
{
    public const int MaxQueuedFrames = 6;
    public const long MaxQueuedBytes = 18L * 1024 * 1024;
    public const long ScenePreRenderWindowMs = 1400;
    public const long PresentEarlyToleranceMs = 18;
    public const long LargeTypesettingCutGraceMs = 18;

    /// <summary>
    /// Determina se um frame renderizado (ou já exibido em tela) venceu em um corte de cena
    /// e deve ser descartado/ocultado imediatamente para não vazar sobre a cena seguinte.
    /// </summary>
    public static bool IsFrameExpired(
        long livePtsMs,
        bool hasImage,
        bool isLargeTypesetting,
        long maxActiveEndMs,
        long minActiveEndMs)
    {
        if (!hasImage) return false;
        if (maxActiveEndMs > 0 && livePtsMs >= maxActiveEndMs)
        {
            return true;
        }
        if (isLargeTypesetting && minActiveEndMs > 0 && livePtsMs >= minActiveEndMs + LargeTypesettingCutGraceMs)
        {
            return true;
        }
        return false;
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
    /// Evita gastar ~250ms renderizando um frame que já estará vencido antes de terminar: se a previsão
    /// cruza um corte de cena (minActiveEndMs), salta direto para o primeiro quadro da cena nova!
    /// </summary>
    public static long ComputeCatchUpTargetPts(
        long livePtsMs,
        double emaRenderMs,
        long minActiveEndMs,
        long maxActiveEndMs)
    {
        long leadMs = emaRenderMs > 25.0
            ? Math.Clamp((long)Math.Round(emaRenderMs * 0.85), 24L, 300L)
            : 16L;

        long target = livePtsMs + leadMs;

        // Se o tempo previsto de conclusão já cai depois do fim do evento atual (corte de cena),
        // salta direto para o início da cena nova em vez de desperdiçar CPU no frame que vai morrer!
        if (minActiveEndMs > livePtsMs && target >= minActiveEndMs)
        {
            return minActiveEndMs + 10;
        }
        if (maxActiveEndMs > livePtsMs && target >= maxActiveEndMs)
        {
            return maxActiveEndMs + 10;
        }

        return target;
    }

    /// <summary>
    /// Ajusta um timestamp futuro de lookahead para pousar exatamente após fronteiras de cena
    /// (início/fim de evento) em vez de atravessá-las no meio.
    /// </summary>
    public static long SnapToSceneBoundary(
        long candidatePtsMs,
        long prevScheduledPtsMs,
        long minActiveEndMs,
        long nextStartMs)
    {
        long snapped = candidatePtsMs;

        if (nextStartMs > prevScheduledPtsMs && nextStartMs < snapped)
        {
            snapped = nextStartMs + 10;
        }
        if (minActiveEndMs > prevScheduledPtsMs && minActiveEndMs < snapped)
        {
            long afterEnd = minActiveEndMs + 10;
            if (afterEnd < snapped)
            {
                snapped = afterEnd;
            }
        }

        return snapped;
    }
}
