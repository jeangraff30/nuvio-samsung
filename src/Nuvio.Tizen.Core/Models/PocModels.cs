namespace Nuvio.Tizen.Core.Models;

public sealed record PlayerTrackOption
{
    public int Index { get; init; }
    public string Label { get; init; } = string.Empty;
    public string Language { get; init; } = "und";
    public string? DisplayName { get; init; }
    public string? ChannelBadge { get; init; }
    public bool IsForced { get; init; }
    public bool IsAudioDescription { get; init; }
    public bool IsOriginal { get; init; }
}

public sealed record IntroSkipSegment
{
    public long StartMs { get; init; }
    public long EndMs { get; init; }
    public string Type { get; init; } = "intro";
    public string Label { get; init; } = "Pular Abertura";
    public string Provider { get; init; } = "introdb";
}

public sealed record PlayerChapterItem
{
    public int Index { get; init; }
    public string Title { get; init; } = string.Empty;
    public long StartMs { get; init; }
    public long EndMs { get; init; }
}

public sealed record StreamPlaybackRequest
{
    public string Url { get; init; } = string.Empty;
    public string Title { get; init; } = "Stream de Teste";
    public bool UseProxy { get; init; } = true;
    public bool AllowProxyFallback { get; init; } = true;
    public Dictionary<string, string>? Headers { get; init; }
    public string? SubtitleUrl { get; init; }
    public int SubtitleDelayMs { get; init; }

    // Metadata & playback preferences (Android NuvioTV 100% parity)
    public string? BackdropUrl { get; init; }
    public string? LogoUrl { get; init; }
    public string? EpisodeSubtitle { get; init; }
    public string? Overview { get; init; }
    public string? ReleaseYear { get; init; }
    public List<string> Cast { get; init; } = new();
    public IntroSkipSegment? IntroSegment { get; init; }
    public List<IntroSkipSegment> SkipIntervals { get; init; } = new();
    public List<PlayerChapterItem> Chapters { get; init; } = new();
    public string? ContentId { get; init; }
    public string? ContentType { get; init; }
    public string? VideoId { get; init; }
    public string? PosterUrl { get; init; }
    public int? Season { get; init; }
    public int? Episode { get; init; }
    public long ResumePositionMs { get; init; }
    public List<ExternalSubtitleItem> AvailableSubtitles { get; init; } = new();
    public string PreferredAudioLanguage { get; init; } = "pt";
    public string PreferredSubtitleLanguage { get; init; } = "pt";
    public int SubtitleFontSize { get; init; } = 36;
    public string SubtitleColorHex { get; init; } = "#FFFFFF";
    public float SubtitleBackgroundAlpha { get; init; } = 0.72f;
    public bool SubtitleBold { get; init; }
    public bool SubtitleOutlineEnabled { get; init; } = true;
    public string SubtitleOutlineColorHex { get; init; } = "#000000";
    public float SubtitleTextOpacity { get; init; } = 1.0f;
    public int SubtitleBottomOffset { get; init; } = 5;
    public float PlaybackSpeed { get; init; } = 1.0f;
    public int AspectModeIndex { get; init; }

    // Stream source details (for StreamInfoOverlay & PlayerBadges)
    public string? StreamAddonName { get; init; }
    public string? StreamName { get; init; }
    public string? StreamDescription { get; init; }
    public long? FileSizeBytes { get; init; }

    // Nuvio TV minimalist player extras (v2.0.0)
    public bool IsTrailer { get; init; }
    public string? KnownAudioLanguage { get; init; }
    public string? Certification { get; init; }
    public List<string> Genres { get; init; } = new();
    public List<CastMemberItem> CastMembers { get; init; } = new();
}

public sealed record StreamCompatibilityReport
{
    public bool IsSafe { get; init; } = true;
    public string VideoFormat { get; init; } = "Desconhecido";
    public string AudioFormat { get; init; } = "Desconhecido";
    public List<string> Warnings { get; init; } = new();
}

public sealed record PlayerTelemetrySnapshot
{
    public string State { get; init; } = "Idle";
    public bool IsLoadingVideo { get; init; }
    public bool HasVideoStarted { get; init; }
    public long PositionMs { get; init; }
    public long DurationMs { get; init; }
    public long BufferedPositionMs { get; init; }
    public int BufferingPercent { get; init; }
    public float PlaybackSpeed { get; init; } = 1.0f;
    public string VideoCodec { get; init; } = "-";
    public string AudioCodec { get; init; } = "-";
    public string Resolution { get; init; } = "-";
    public double Fps { get; init; }
    public int VideoBitrateKbps { get; init; }
    public int AudioBitrateKbps { get; init; }
    public int AudioSampleRateHz { get; init; }
    public int AudioChannels { get; init; }
    public int AudioTrackCount { get; init; }
    public int SelectedAudioTrack { get; init; } = -1;
    public string AudioTrackLabel { get; init; } = "-";
    public List<PlayerTrackOption> AudioTracks { get; init; } = new();
    public int SubtitleTrackCount { get; init; }
    public int SelectedSubtitleTrack { get; init; } = -1;
    public string SubtitleTrackLabel { get; init; } = "Off";
    public int SelectedExternalSubtitleIndex { get; init; } = -1;
    public string SubtitleFormat { get; init; } = "-";
    public string SubtitleSource { get; init; } = "-";
    public List<PlayerTrackOption> EmbeddedSubtitleTracks { get; init; } = new();
    public int SubtitleDelayMs { get; init; }
    public int AspectModeIndex { get; init; }
    public string DisplayMode { get; init; } = "Fit (Original)";
    public bool EffectiveNeedsLetterboxMask { get; init; } = true;
    public bool IsMuted { get; init; }
    public float Volume { get; init; } = 1.0f;
    public bool ReplayGainEnabled { get; init; }
    public string EngineName { get; init; } = "Tizen AVPlay (Hardware)";
    public string RouteLabel { get; init; } = "Direto Hardware";
    public string? StreamAddonName { get; init; }
    public string? StreamName { get; init; }
    public string? StreamDescription { get; init; }
    public long? FileSizeBytes { get; init; }
    public long PlaybackUptimeSec { get; init; }
    public string? LastError { get; init; }
    public string? ActiveUrl { get; init; }
    public string? ResolvedUrl { get; init; }
    public double ProxyMbps { get; init; }
    public long ProxyBytesTransferred { get; init; }
    public string CurrentSubtitleText { get; init; } = string.Empty;
    public List<string> CompatibilityWarnings { get; init; } = new();
}

public sealed record RemoteKeyRecord
{
    public string KeyName { get; init; } = string.Empty;
    public string State { get; init; } = string.Empty;
    public long HeldMs { get; init; }
    public bool IsLongPress { get; init; }
    public DateTimeOffset TimestampUtc { get; init; } = DateTimeOffset.UtcNow;
}

public sealed record LanStatusResponse
{
    public string AppVersion { get; init; } = "0.1.0";
    public string TizenPlatformVersion { get; init; } = "Unknown";
    public string LanUrl { get; init; } = string.Empty;
    public string ProxyBaseUrl { get; init; } = string.Empty;
    public bool BlurEnabled { get; init; }
    public string LastActionMessage { get; init; } = string.Empty;
    public PlayerTelemetrySnapshot Player { get; init; } = new();
    public List<RemoteKeyRecord> RecentKeys { get; init; } = new();
}

public sealed record LanCommandRequest
{
    public string Command { get; init; } = string.Empty;
    public int? Value { get; init; }
}
