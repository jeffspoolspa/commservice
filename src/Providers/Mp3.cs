namespace Providers;

/// <summary>Cuts an MP3 recording into shorter recordings at frame boundaries, without decoding it. An MP3 is a run
/// of small frames, each a few hundredths of a second, so a cut between two frames loses nothing that can be heard.</summary>
public static class Mp3
{
    private static readonly int[] Rates1 = [0, 32, 40, 48, 56, 64, 80, 96, 112, 128, 160, 192, 224, 256, 320];
    private static readonly int[] Rates2 = [0, 8, 16, 24, 32, 40, 48, 56, 64, 80, 96, 112, 128, 144, 160];
    private static readonly int[] Hertz = [44100, 48000, 32000];

    /// <summary>The recording in pieces of at most <paramref name="longest"/> each; one piece when it is already
    /// short enough. Null when it is not an MP3 this can follow from frame to frame (then it cannot be cut here).</summary>
    public static IReadOnlyList<ReadOnlyMemory<byte>>? Pieces(byte[] recording, TimeSpan longest)
    {
        var at = 0;
        // An ID3v2 tag at the front: ten bytes of header, then as many as its four 7-bit size bytes say.
        if (recording.Length > 10 && recording[0] == 'I' && recording[1] == 'D' && recording[2] == '3')
            at = 10 + ((recording[6] & 0x7F) << 21 | (recording[7] & 0x7F) << 14 | (recording[8] & 0x7F) << 7 | (recording[9] & 0x7F));

        var pieces = new List<ReadOnlyMemory<byte>>();
        // The first piece keeps whatever stands before the first frame.
        var (start, seconds, frames, skipped) = (0, 0d, 0, 0);
        while (at + 4 <= recording.Length)
        {
            if (Frame(recording, at) is not var (length, duration) || at + length > recording.Length)
            {
                // Not a frame here (a tag, padding, a torn end): look one byte on, within reason.
                if (++skipped > 64 * 1024) return null;
                at++;
                continue;
            }
            if (seconds > 0 && seconds + duration > longest.TotalSeconds)
            {
                pieces.Add(recording.AsMemory(start, at - start));
                (start, seconds) = (at, 0);
            }
            at += length;
            seconds += duration;
            frames++;
        }
        if (frames < 10) return null;
        if (pieces.Count == 0) return [recording];
        pieces.Add(recording.AsMemory(start, recording.Length - start));
        return pieces;
    }

    /// <summary>How long a recording (or a piece of one) plays, by its frames. Zero when it has none.</summary>
    public static double Seconds(ReadOnlySpan<byte> recording)
    {
        var at = 0;
        if (recording.Length > 10 && recording[0] == 'I' && recording[1] == 'D' && recording[2] == '3')
            at = 10 + ((recording[6] & 0x7F) << 21 | (recording[7] & 0x7F) << 14 | (recording[8] & 0x7F) << 7 | (recording[9] & 0x7F));
        var seconds = 0d;
        while (at + 4 <= recording.Length)
        {
            if (Frame(recording, at) is not var (length, duration) || at + length > recording.Length) { at++; continue; }
            at += length;
            seconds += duration;
        }
        return seconds;
    }

    /// <summary>The length in bytes and in seconds of the layer III frame whose header is here, if one is.</summary>
    private static (int Length, double Seconds)? Frame(ReadOnlySpan<byte> bytes, int at)
    {
        if (bytes[at] != 0xFF || (bytes[at + 1] & 0xE0) != 0xE0) return null;
        var version = (bytes[at + 1] >> 3) & 3;      // 3: MPEG 1, 2: MPEG 2, 0: MPEG 2.5
        var layer = (bytes[at + 1] >> 1) & 3;        // 1: layer III
        var rate = (bytes[at + 2] >> 4) & 0xF;
        var sampling = (bytes[at + 2] >> 2) & 3;
        if (version == 1 || layer != 1 || rate is 0 or 15 || sampling == 3) return null;

        var first = version == 3;
        var hertz = Hertz[sampling] / (version switch { 3 => 1, 2 => 2, _ => 4 });
        var kilobits = (first ? Rates1 : Rates2)[rate];
        var padding = (bytes[at + 2] >> 1) & 1;
        var length = (first ? 144 : 72) * kilobits * 1000 / hertz + padding;
        return length < 24 ? null : (length, (first ? 1152d : 576d) / hertz);
    }
}
