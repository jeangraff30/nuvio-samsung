using Nuvio.Tizen.Core.Subtitles;
using Xunit;

namespace Nuvio.Tizen.Core.Tests;

public sealed class SubtitleParserTests
{
    [Fact]
    public void Parses_Srt_Strips_Tags_And_Applies_Delay()
    {
        const string srt = """
            1
            00:00:01,000 --> 00:00:03,500
            <i>{\an8}Olá, Tizen 9!</i>

            2
            00:00:05,000 --> 00:00:07,000
            Segunda linha &amp; teste
            """;

        var parser = new SubtitleParser();
        int count = parser.LoadFromString(srt);

        Assert.Equal(2, count);
        Assert.Equal(string.Empty, parser.FindActiveText(500));
        Assert.Equal("Olá, Tizen 9!", parser.FindActiveText(1500));
        Assert.Equal("Segunda linha & teste", parser.FindActiveText(5500));

        // +1000ms delay pushes cue #1 from 1000..3500 to 2000..4500
        Assert.Equal(string.Empty, parser.FindActiveText(1500, delayOffsetMs: 1000));
        Assert.Equal("Olá, Tizen 9!", parser.FindActiveText(4000, delayOffsetMs: 1000));
    }

    [Fact]
    public void Parses_WebVtt_With_Short_And_Full_Timestamps()
    {
        const string vtt = """
            WEBVTT

            00:10.000 --> 00:12.500
            Cue curto

            01:00:00.000 --> 01:00:02.000
            <b>Cue longo</b>
            """;

        var parser = new SubtitleParser();
        int count = parser.LoadFromString(vtt);

        Assert.Equal(2, count);
        Assert.Equal("Cue curto", parser.FindActiveText(11_000));
        Assert.Equal("Cue longo", parser.FindActiveText(3_601_000));
    }

    [Fact]
    public void GetCuesNearPosition_Returns_Cues_Within_Sync_Window()
    {
        const string srt = """
            1
            00:00:10,000 --> 00:00:12,000
            Fala inicial

            2
            00:05:00,000 --> 00:05:03,000
            Fala do meio

            3
            00:05:20,000 --> 00:05:24,000
            Fala próxima

            4
            00:20:00,000 --> 00:20:02,000
            Fala distante
            """;

        var parser = new SubtitleParser();
        parser.LoadFromString(srt);

        var nearby = parser.GetCuesNearPosition(playbackPositionMs: 310_000, windowMs: 60_000);
        Assert.Equal(2, nearby.Count);
        Assert.Equal("Fala do meio", nearby[0].Text);
        Assert.Equal("Fala próxima", nearby[1].Text);
    }

    [Fact]
    public void MkvLiveAssDemuxer_Masks_Ass_Blocks_To_Ebml_Void_Preserving_Video_And_Extracting_Ass()
    {
        // Build a valid MKV Cluster containing:
        // 1) Timestamp = 1000ms (0xE7 0x82 0x03 0xE8)
        // 2) Video SimpleBlock track #1 (0xA3) -> MUST remain 0xA3 untouched!
        // 3) ASS BlockGroup track #6 (0xA0) -> MUST be extracted AND flipped to EBML Void 0xEC!
        // 4) ASS SimpleBlock track #6 (0xA3) -> MUST be extracted AND flipped to EBML Void 0xEC!
        var assText1 = System.Text.Encoding.UTF8.GetBytes("1,0,OP2,,0,0,0,fx,Hello");
        var assText2 = System.Text.Encoding.UTF8.GetBytes("2,0,OP2,,0,0,0,fx,World");

        var block1Payload = new List<byte> { 0x86, 0x00, 0x64, 0x00 }; // track#6, +100ms, flags=0
        block1Payload.AddRange(assText1);
        var block1Elem = new List<byte> { 0xA1, (byte)(0x80 | block1Payload.Count) };
        block1Elem.AddRange(block1Payload);
        var durElem = new byte[] { 0x9B, 0x82, 0x01, 0xF4 }; // 500ms
        var bgContent = new List<byte>();
        bgContent.AddRange(block1Elem);
        bgContent.AddRange(durElem);

        var videoSimplePayload = new byte[] { 0x81, 0x00, 0x00, 0x80, 0xDE, 0xAD, 0xBE, 0xEF }; // track#1 video
        var assSimplePayload = new List<byte> { 0x86, 0x01, 0x2C, 0x00 }; // track#6, +300ms
        assSimplePayload.AddRange(assText2);

        var clusterBody = new List<byte>();
        clusterBody.AddRange(new byte[] { 0xE7, 0x82, 0x03, 0xE8 }); // Cluster Timestamp = 1000ms

        int videoElemRelIdx = clusterBody.Count;
        clusterBody.Add(0xA3);
        clusterBody.Add((byte)(0x80 | videoSimplePayload.Length));
        clusterBody.AddRange(videoSimplePayload);

        int bgElemRelIdx = clusterBody.Count;
        clusterBody.Add(0xA0);
        clusterBody.Add((byte)(0x80 | bgContent.Count));
        clusterBody.AddRange(bgContent);

        int assSimpleRelIdx = clusterBody.Count;
        clusterBody.Add(0xA3);
        clusterBody.Add((byte)(0x80 | assSimplePayload.Count));
        clusterBody.AddRange(assSimplePayload);

        var stream = new List<byte> { 0x1F, 0x43, 0xB6, 0x75, (byte)(0x80 | clusterBody.Count) };
        int bodyOffset = stream.Count;
        stream.AddRange(clusterBody);
        var raw = stream.ToArray();

        // Feed in 2 chunks split right in the middle of the video block so _carryLen > 0 during ASS masking!
        int splitAt = bodyOffset + videoElemRelIdx + 5;
        var chunk1 = raw[..splitAt];
        var chunk2 = raw[splitAt..];

        var extracted = new List<MkvAssBlock>();
        var demuxer = new MkvLiveAssDemuxer(new[] { 6 }, 1_000_000L, b => extracted.Add(b), maskAssBlocksForPlayer: true);
        demuxer.Feed(0, chunk1, 0, chunk1.Length);
        demuxer.Feed(chunk1.Length, chunk2, 0, chunk2.Length);

        // Both ASS blocks extracted intact for libass
        Assert.Equal(2, extracted.Count);
        Assert.Equal(1100, extracted[0].StartMs);
        Assert.Equal(500, extracted[0].DurationMs);
        Assert.Contains("Hello", extracted[0].RawChunk);
        Assert.Equal(1300, extracted[1].StartMs);
        Assert.Contains("World", extracted[1].RawChunk);

        // Reassembled bytes sent to TV Player: video untouched (0xA3), both ASS elements flipped to EBML Void (0xEC), exact same length!
        var output = chunk1.Concat(chunk2).ToArray();
        Assert.Equal(raw.Length, output.Length);
        Assert.Equal(0xA3, output[bodyOffset + videoElemRelIdx]);
        Assert.Equal(0xEC, output[bodyOffset + bgElemRelIdx]);
        Assert.Equal(0xEC, output[bodyOffset + assSimpleRelIdx]);
        Assert.Equal(2, demuxer.MaskedBlockCount);
    }

    [Fact]
    public void MkvTrackMetadataParser_CapturesExactAssTrackTypeOffsetForControlPatching()
    {
        static byte[] MakeElem(uint id, byte[] payload)
        {
            var list = new List<byte>();
            if (id > 0xFFFFFF) list.Add((byte)(id >> 24));
            if (id > 0xFFFF) list.Add((byte)((id >> 16) & 0xFF));
            if (id > 0xFF) list.Add((byte)((id >> 8) & 0xFF));
            list.Add((byte)(id & 0xFF));
            list.Add((byte)(0x80 | payload.Length));
            list.AddRange(payload);
            return list.ToArray();
        }

        // Track 1: Audio (TrackType 0x02)
        var audioEntry = new List<byte>();
        audioEntry.AddRange(MakeElem(0xD7, new byte[] { 1 }));
        audioEntry.AddRange(MakeElem(0x83, new byte[] { 0x02 }));
        audioEntry.AddRange(MakeElem(0x86, System.Text.Encoding.ASCII.GetBytes("A_AAC")));

        // Track 2: Plain SRT subtitle (TrackType 0x11, S_TEXT/UTF8) -> MUST NOT be in ASS patch list
        var srtEntry = new List<byte>();
        srtEntry.AddRange(MakeElem(0xD7, new byte[] { 2 }));
        srtEntry.AddRange(MakeElem(0x83, new byte[] { 0x11 }));
        srtEntry.AddRange(MakeElem(0x86, System.Text.Encoding.ASCII.GetBytes("S_TEXT/UTF8")));

        // Track 3: ASS subtitle (TrackType 0x11, S_TEXT/ASS) -> MUST be in ASS patch list at exact 0x11 byte!
        var assEntry = new List<byte>();
        assEntry.AddRange(MakeElem(0xD7, new byte[] { 3 }));
        assEntry.AddRange(MakeElem(0x83, new byte[] { 0x11 }));
        assEntry.AddRange(MakeElem(0x86, System.Text.Encoding.ASCII.GetBytes("S_TEXT/ASS")));
        assEntry.AddRange(MakeElem(0x63A2, System.Text.Encoding.UTF8.GetBytes("[Script Info]\nPlayResX: 1920\n")));

        var tracksPayload = new List<byte>();
        tracksPayload.AddRange(MakeElem(0xAE, audioEntry.ToArray()));
        tracksPayload.AddRange(MakeElem(0xAE, srtEntry.ToArray()));
        tracksPayload.AddRange(MakeElem(0xAE, assEntry.ToArray()));

        var segPayload = MakeElem(0x1654AE6B, tracksPayload.ToArray());
        var mkv = new List<byte>();
        mkv.AddRange(MakeElem(0x1A45DFA3, new byte[] { 0x42, 0x86, 0x81, 0x01 }));
        mkv.AddRange(MakeElem(0x18538067, segPayload));
        var raw = mkv.ToArray();

        var meta = MkvTrackMetadataParser.TryParse(raw, raw.Length);
        Assert.NotNull(meta);
        Assert.True(meta!.HasAssSubtitleTrack);
        Assert.Single(meta.AudioTracks);
        Assert.Equal(2, meta.SubtitleTracks.Count);

        var patchOffsets = meta.GetAssTrackTypePatchOffsets();
        Assert.Single(patchOffsets);
        Assert.Equal(0x11, raw[patchOffsets[0]]);

        // Simulate proxy patching that 1 byte to 0x20 (Control): re-parsing hides ONLY the ASS track, leaving audio + SRT intact!
        var patched = (byte[])raw.Clone();
        patched[patchOffsets[0]] = 0x20;
        var patchedMeta = MkvTrackMetadataParser.TryParse(patched, patched.Length);
        Assert.NotNull(patchedMeta);
        Assert.False(patchedMeta!.HasAssSubtitleTrack);
        Assert.Single(patchedMeta.AudioTracks);
        Assert.Single(patchedMeta.SubtitleTracks);
        Assert.Equal("S_TEXT/UTF8", patchedMeta.SubtitleTracks[0].CodecId);
    }

    [Fact]
    public void MkvTrackMetadataParser_DetectsTruncatedTracksAndParsesCompleteElementWithAbsoluteOffsets()
    {
        static byte[] MakeElem(uint id, byte[] payload)
        {
            var list = new List<byte>();
            if (id > 0xFFFFFF) list.Add((byte)(id >> 24));
            if (id > 0xFFFF) list.Add((byte)((id >> 16) & 0xFF));
            if (id > 0xFF) list.Add((byte)((id >> 8) & 0xFF));
            list.Add((byte)(id & 0xFF));
            if (payload.Length < 127)
            {
                list.Add((byte)(0x80 | payload.Length));
            }
            else
            {
                list.Add((byte)(0x40 | ((payload.Length >> 8) & 0x3F)));
                list.Add((byte)(payload.Length & 0xFF));
            }
            list.AddRange(payload);
            return list.ToArray();
        }

        var bigCodecPriv = System.Text.Encoding.UTF8.GetBytes("[Script Info]\nPlayResX: 1920\n" + new string(';', 300));

        var ass1 = new List<byte>();
        ass1.AddRange(MakeElem(0xD7, new byte[] { 5 }));
        ass1.AddRange(MakeElem(0x83, new byte[] { 0x11 }));
        ass1.AddRange(MakeElem(0x86, System.Text.Encoding.ASCII.GetBytes("S_TEXT/ASS")));
        ass1.AddRange(MakeElem(0x63A2, bigCodecPriv));

        var ass2 = new List<byte>();
        ass2.AddRange(MakeElem(0xD7, new byte[] { 6 }));
        ass2.AddRange(MakeElem(0x83, new byte[] { 0x11 }));
        ass2.AddRange(MakeElem(0x22B59C, System.Text.Encoding.ASCII.GetBytes("por")));
        ass2.AddRange(MakeElem(0x86, System.Text.Encoding.ASCII.GetBytes("S_TEXT/ASS")));
        ass2.AddRange(MakeElem(0x63A2, bigCodecPriv));

        var tracksPayload = new List<byte>();
        tracksPayload.AddRange(MakeElem(0xAE, ass1.ToArray()));
        tracksPayload.AddRange(MakeElem(0xAE, ass2.ToArray()));
        var tracksElem = MakeElem(0x1654AE6B, tracksPayload.ToArray());

        var mkv = new List<byte>();
        mkv.AddRange(MakeElem(0x1A45DFA3, new byte[] { 0x42, 0x86, 0x81, 0x01 }));
        var segHeaderAndTracks = MakeElem(0x18538067, tracksElem);
        mkv.AddRange(segHeaderAndTracks);
        var fullRaw = mkv.ToArray();

        // Simulate initial 256KB probe cutting right in the middle of Track #5's CodecPrivate (before Track #6!)
        int cutLen = fullRaw.Length - ass2.Count - 120;
        var partial = MkvTrackMetadataParser.TryParse(fullRaw, cutLen);
        Assert.NotNull(partial);
        Assert.True(partial!.IsTracksIncomplete);
        Assert.True(partial.TracksOffset > 0);
        Assert.Equal(tracksElem.Length, partial.TracksTotalBytes);
        // Track #5's CodecPrivate was truncated so it MUST NOT be hidden prematurely!
        Assert.Empty(partial.GetAssTrackTypePatchOffsets());

        // Now simulate FetchCompleteMkvTracksAsync fetching the exact Tracks element slice
        var fetchedTracks = fullRaw[(int)partial.TracksOffset..((int)partial.TracksOffset + (int)partial.TracksTotalBytes)];
        var complete = MkvTrackMetadataParser.TryParseCompleteTracksElement(fetchedTracks, fetchedTracks.Length, partial.TracksOffset, partial);
        Assert.NotNull(complete);
        Assert.False(complete!.IsTracksIncomplete);
        Assert.Equal(2, complete.SubtitleTracks.Count);
        Assert.All(complete.SubtitleTracks, t => Assert.False(string.IsNullOrWhiteSpace(t.CodecPrivate)));

        var offsets = complete.GetAssTrackTypePatchOffsets();
        Assert.Equal(2, offsets.Count);
        Assert.Equal(0x11, fullRaw[offsets[0]]);
        Assert.Equal(0x11, fullRaw[offsets[1]]);
    }
}
