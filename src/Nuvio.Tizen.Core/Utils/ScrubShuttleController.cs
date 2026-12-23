namespace Nuvio.Tizen.Core.Utils;

public enum ScrubMode
{
    Idle,
    TapStep,
    Shuttle
}

public enum ScrubPressOutcome
{
    Ignored,
    TapStepped,
    ShuttleEntered,
    ShuttleStepped
}

/// <summary>
/// Controlador híbrido de navegação na linha do tempo do player:
/// - Toque rápido em Direita/Esquerda: salto discreto (±10s, empilhável em toques rápidos, aplica após soltar).
/// - Segurar Direita/Esquerda (>= 350ms ou repetição de tecla): entra no modo contínuo em 1x;
///   soltar mantém correndo; novos toques na mesma direção aumentam 1x → 2x → 3x → 4x → 5x (máx. 5x);
///   toque na direção oposta inverte imediatamente em 1x; OK/Play/Pause confirma e para o modo contínuo.
/// </summary>
public sealed class ScrubShuttleController
{
    public const int MaxSpeedLevel = 5;
    public const long HoldToShuttleMs = 350;
    private const long DuplicatePressDebounceMs = 70;

    // Velocidades base (ms de vídeo por segundo real) calibradas para episódios de ~45 min.
    // Escalonadas suavemente conforme a duração total (trailers curtos vs filmes longos).
    private static readonly double[] BaseSpeedsMsPerSec =
    {
        8_000.0,   // 1x: 8s/s  (preciso para cenas próximas)
        20_000.0,  // 2x: 20s/s
        45_000.0,  // 3x: 45s/s
        100_000.0, // 4x: 1m40s/s
        220_000.0  // 5x: 3m40s/s (máximo)
    };

    private bool _keyHeld;
    private long _pressStartTicks;
    private long _lastStepTicks;

    public ScrubMode Mode { get; private set; } = ScrubMode.Idle;
    public bool IsActive => Mode != ScrubMode.Idle;
    public bool IsShuttleActive => Mode == ScrubMode.Shuttle;
    public int Direction { get; private set; }
    public int SpeedLevel { get; private set; }
    public long OriginMs { get; private set; }
    public double TargetMs { get; private set; }
    public bool WasPlayingBeforeScrub { get; private set; }
    public long LastTickTicks { get; private set; }

    public string SpeedLabel => Mode == ScrubMode.Shuttle && SpeedLevel > 0 ? $"{SpeedLevel}x" : string.Empty;

    public static double ComputeSpeedMsPerSec(long durationMs, int speedLevel)
    {
        if (speedLevel <= 0) return 0.0;
        int idx = Math.Clamp(speedLevel, 1, MaxSpeedLevel) - 1;
        double scale = durationMs > 0
            ? Math.Clamp(durationMs / 2_700_000.0, 0.25, 1.5)
            : 1.0;
        return BaseSpeedsMsPerSec[idx] * scale;
    }

    public ScrubPressOutcome HandlePress(
        int direction,
        long currentPosMs,
        long durationMs,
        bool isCurrentlyPlaying,
        long nowMs,
        int tapStepMs = 10_000)
    {
        if (direction == 0) return ScrubPressOutcome.Ignored;
        int dir = direction > 0 ? 1 : -1;
        long maxPos = durationMs > 1000 ? durationMs - 1000 : (durationMs > 0 ? durationMs : long.MaxValue);

        if (Mode == ScrubMode.Idle)
        {
            long clampedOrigin = Math.Clamp(Math.Max(0L, currentPosMs), 0L, maxPos);
            Mode = ScrubMode.TapStep;
            OriginMs = clampedOrigin;
            TargetMs = Math.Clamp(clampedOrigin + dir * (double)tapStepMs, 0.0, maxPos);
            Direction = dir;
            SpeedLevel = 0;
            WasPlayingBeforeScrub = isCurrentlyPlaying;
            _keyHeld = true;
            _pressStartTicks = nowMs;
            _lastStepTicks = nowMs;
            LastTickTicks = nowMs;
            return ScrubPressOutcome.TapStepped;
        }

        if (Mode == ScrubMode.TapStep)
        {
            // Repetição contínua do SO enquanto o botão segue pressionado -> entra no modo contínuo 1x
            if (_keyHeld && Direction == dir)
            {
                if ((nowMs - _pressStartTicks) < DuplicatePressDebounceMs)
                {
                    return ScrubPressOutcome.Ignored;
                }
                Mode = ScrubMode.Shuttle;
                SpeedLevel = 1;
                LastTickTicks = nowMs;
                _lastStepTicks = nowMs;
                return ScrubPressOutcome.ShuttleEntered;
            }

            // Novo toque rápido empilhado (+10s, +20s, +30s ou correção no sentido oposto)
            Direction = dir;
            TargetMs = Math.Clamp(TargetMs + dir * (double)tapStepMs, 0.0, maxPos);
            _keyHeld = true;
            _pressStartTicks = nowMs;
            _lastStepTicks = nowMs;
            LastTickTicks = nowMs;
            return ScrubPressOutcome.TapStepped;
        }

        // Mode == ScrubMode.Shuttle
        if (_keyHeld && Direction == dir)
        {
            // Ignora key-repeat enquanto a tecla segue pressionada para não pular 1x -> 5x de uma vez
            return ScrubPressOutcome.Ignored;
        }
        if (Direction == dir && (nowMs - _lastStepTicks) < DuplicatePressDebounceMs)
        {
            return ScrubPressOutcome.Ignored;
        }

        if (Direction == dir)
        {
            SpeedLevel = Math.Min(MaxSpeedLevel, SpeedLevel + 1);
        }
        else
        {
            Direction = dir;
            SpeedLevel = 1;
        }

        _keyHeld = true;
        _lastStepTicks = nowMs;
        return ScrubPressOutcome.ShuttleStepped;
    }

    /// <summary>
    /// Retorna true quando soltou após toque curto (deve agendar commit curto de empilhamento);
    /// retorna false no modo contínuo 1x..5x (continua rodando até OK / Play / Pause / Voltar).
    /// </summary>
    public bool HandleKeyUp()
    {
        _keyHeld = false;
        return Mode == ScrubMode.TapStep;
    }

    public (bool StillActive, bool JustEnteredShuttle, bool HitBoundary) AdvanceTick(long nowMs, long durationMs)
    {
        if (Mode == ScrubMode.Idle)
        {
            return (false, false, false);
        }

        if (Mode == ScrubMode.TapStep)
        {
            if (_keyHeld && (nowMs - _pressStartTicks) >= HoldToShuttleMs)
            {
                Mode = ScrubMode.Shuttle;
                SpeedLevel = 1;
                LastTickTicks = nowMs;
                _lastStepTicks = nowMs;
                return (true, true, false);
            }
            return (true, false, false);
        }

        if (Direction == 0 || SpeedLevel <= 0)
        {
            return (false, false, false);
        }

        double dtSec = Math.Clamp((nowMs - LastTickTicks) / 1000.0, 0.008, 0.12);
        LastTickTicks = nowMs;

        double speedMsPerSec = ComputeSpeedMsPerSec(durationMs, SpeedLevel);
        long maxPos = durationMs > 1000 ? durationMs - 1000 : (durationMs > 0 ? durationMs : long.MaxValue);

        double next = TargetMs + Direction * speedMsPerSec * dtSec;
        bool hitBoundary = (Direction < 0 && next <= 0.0) ||
                           (Direction > 0 && durationMs > 0 && next >= maxPos);

        TargetMs = Math.Clamp(next, 0.0, maxPos);
        return (true, false, hitBoundary);
    }

    public void Reset()
    {
        Mode = ScrubMode.Idle;
        Direction = 0;
        SpeedLevel = 0;
        OriginMs = 0;
        TargetMs = 0;
        WasPlayingBeforeScrub = false;
        LastTickTicks = 0;
        _keyHeld = false;
        _pressStartTicks = 0;
        _lastStepTicks = 0;
    }
}
