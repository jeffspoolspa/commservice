using Providers;

namespace Application.Tests;

public class Mp3Tests
{
    /// <summary>MPEG 2 layer III, 32 kbit/s at 16 kHz: frames of 144 bytes and 0.036 seconds.</summary>
    private static byte[] Recording(int frames, int tag = 0)
    {
        var bytes = new byte[(tag > 0 ? 10 + tag : 0) + frames * 144];
        var at = 0;
        if (tag > 0)
        {
            "ID3"u8.CopyTo(bytes);
            (bytes[8], bytes[9]) = ((byte)(tag >> 7), (byte)(tag & 0x7F));
            at = 10 + tag;
        }
        for (var frame = 0; frame < frames; frame++, at += 144)
            (bytes[at], bytes[at + 1], bytes[at + 2], bytes[at + 3]) = (0xFF, 0xF3, 0x48, (byte)frame);
        return bytes;
    }

    [Fact]
    public void A_short_recording_is_one_piece_and_is_itself()
    {
        var recording = Recording(100);
        var pieces = Mp3.Pieces(recording, TimeSpan.FromSeconds(10))!;
        Assert.Equal(recording, Assert.Single(pieces).ToArray());
    }

    [Fact]
    public void A_long_recording_is_cut_between_frames_and_nothing_is_lost()
    {
        var recording = Recording(1000, tag: 300);      // 36 seconds
        var pieces = Mp3.Pieces(recording, TimeSpan.FromSeconds(10))!;

        Assert.Equal(4, pieces.Count);
        Assert.Equal(recording, pieces.SelectMany(p => p.ToArray()).ToArray());
        // 277 frames are 9.972 seconds; a 278th would pass ten.
        Assert.Equal([310 + 277 * 144, 277 * 144, 277 * 144, 169 * 144], pieces.Select(p => p.Length));
        Assert.All(pieces.Skip(1), piece => Assert.Equal((0xFF, 0xF3), (piece.Span[0], piece.Span[1])));
    }

    [Fact]
    public void What_is_not_an_mp3_cannot_be_cut()
    {
        Assert.Null(Mp3.Pieces([.. "RIFF"u8, .. new byte[200_000]], TimeSpan.FromSeconds(10)));
        Assert.Null(Mp3.Pieces([], TimeSpan.FromSeconds(10)));
    }

    /// <summary>Against a real recording, when one is at hand: MP3_SAMPLE=/path/to/recording.mp3.</summary>
    [Fact]
    public void A_real_recording_is_followed_from_its_first_frame_to_its_last()
    {
        if (Environment.GetEnvironmentVariable("MP3_SAMPLE") is not { Length: > 0 } path) return;
        var recording = File.ReadAllBytes(path);
        var pieces = Mp3.Pieces(recording, TimeSpan.FromSeconds(20))!;
        Assert.True(pieces.Count > 1, "a real recording of over 20 seconds was not cut");
        Assert.Equal(recording, pieces.SelectMany(p => p.ToArray()).ToArray());
        Console.WriteLine($"real recording: {recording.Length} bytes in {pieces.Count} pieces of {string.Join(", ", pieces.Select(p => p.Length))}");
    }
}
