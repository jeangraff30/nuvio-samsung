namespace Nuvio.Tizen.Core.Utils;

/// <summary>
/// Controlador puro do avanço/retrocesso escalonado em 5 velocidades (1x até 5x):
/// - 1º toque para Direita/Esquerda: inicia deslocamento contínuo em 1x.
/// - Toques seguintes na mesma direção: aumenta 1x → 2x → 3x → 4x → 5x (máximo 5x).
/// - Toque na direção oposta: inverte o sentido imediatamente em 1x.
/// - Repetições automáticas de tecla (key-repeat do SO enquanto segura) são ignoradas
///   para não pular direto de 1x para 5x em um único toque mais longo.
/// </summary>
public sealed class ScrubShuttleController
{
    public const int MaxSpeedLevel = 5;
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
    private long _lastStepTicks;

    public bool IsActive { get; private set; }
    public int Direction { get; private set; }
    public int SpeedLevel { get; private set; }
    public long OriginMs { get; private set; }
    public double TargetMs { get; private set; }
    public bool WasPlayingBeforeScrub { get; private set; }
    public long LastTickTicks { get; private set; }

    public string SpeedLabel => IsActive && SpeedLevel > 0 ? $"{SpeedLevel}x" : string.Empty;

    public static double ComputeSpeedMsPerSec(long durationMs, int speedLevel)
    {
        if (speedLevel <= 0) return 0.0;
        int idx = Math.Clamp(speedLevel, 1, MaxSpeedLevel) - 1;
        double scale = durationMs > 0
            ? Math.Clamp(durationMs / 2_700_000.0, 0.25, 1.5)
            : 1.0;
        return BaseSpeedsMsPerSec[idx] * scale;
    }

    /// <summary>
    /// Registra um pressionamento de Direita (+1) ou Esquerda (-1).
    /// Retorna true se o estado mudou (iniciou, acelerou ou inverteu).
    /// </summary>
    public bool HandlePress(int direction, long currentPosMs, long durationMs, bool isCurrentlyPlaying, long nowMs, bool allowKeyRepeat = false)
    {
        if (direction == 0) return false;
        int dir = direction > 0 ? 1 : -1;

        if (!allowKeyRepeat)
        {
            // Ignora key-repeat contínuo do controle remoto enquanto o mesmo botão segue segurado
            if (_keyHeld && IsActive && Direction == dir)
            {
                return false;
            }
            // Evita disparo duplo acidental no mesmo quadro entre Window.KeyEvent e View.KeyEvent
            if (IsActive && Direction == dir && (nowMs - _lastStepTicks) < DuplicatePressDebounceMs)
            {
                return false;
            }
        }

        if (!IsActive)
        {
            long maxPos = durationMs > 1000 ? durationMs - 1000 : (durationMs > 0 ? durationMs : long.MaxValue);
            long clampedOrigin = Math.Clamp(Math.Max(0L, currentPosMs), 0L, maxPos);
            IsActive = true;
            OriginMs = clampedOrigin;
            TargetMs = clampedOrigin;
            Direction = dir;
            SpeedLevel = 1;
            WasPlayingBeforeScrub = isCurrentlyPlaying;
            LastTickTicks = nowMs;
        }
        else if (Direction == dir)
        {
            SpeedLevel = Math.Min(MaxSpeedLevel, SpeedLevel + 1);
        }
        else
        {
            Direction = dir;
            SpeedLevel = 1;
        }

        _keyHeld = !allowKeyRepeat;
        _lastStepTicks = nowMs;
        return true;
    }

    public void HandleKeyUp()
    {
        _keyHeld = false;
    }

    /// <summary>
    /// Avança a posição alvo de acordo com a marcha atual (1x..5x).
    /// </summary>
    public (bool StillActive, bool HitBoundary) AdvanceTick(long nowMs, long durationMs)
    {
        if (!IsActive || Direction == 0 || SpeedLevel <= 0)
        {
            return (false, false);
        }

        double dtSec = Math.Clamp((nowMs - LastTickTicks) / 1000.0, 0.008, 0.12);
        LastTickTicks = nowMs;

        double speedMsPerSec = ComputeSpeedMsPerSec(durationMs, SpeedLevel);
        long maxPos = durationMs > 1000 ? durationMs - 1000 : (durationMs > 0 ? durationMs : long.MaxValue);

        double next = TargetMs + Direction * speedMsPerSec * dtSec;
        bool hitBoundary = (Direction < 0 && next <= 0.0) ||
                           (Direction > 0 && durationMs > 0 && next >= maxPos);

        TargetMs = Math.Clamp(next, 0.0, maxPos);
        return (true, hitBoundary);
    }

    public void Reset()
    {
        IsActive = false;
        Direction = 0;
        SpeedLevel = 0;
        OriginMs = 0;
        TargetMs = 0;
        WasPlayingBeforeScrub = false;
        LastTickTicks = 0;
        _keyHeld = false;
        _lastStepTicks = 0;
    }
}
