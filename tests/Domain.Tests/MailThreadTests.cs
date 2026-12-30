using Domain.Communications;

namespace Domain.Tests;

public class MailThreadTests
{
    [Fact]
    public void An_answer_names_the_email_it_answers_last_after_everything_that_one_answered()
    {
        var seen = MailThread.Seen("<c@mail.example.com>", "<a@mail.example.com>\r\n <b@mail.example.com>", "<b@mail.example.com>")!;
        Assert.Equal(["<a@mail.example.com>", "<b@mail.example.com>", "<c@mail.example.com>"], seen.Answer()!.Answers);
        Assert.Null(seen.Answer()!.MessageId);     // the provider gives ours its own
    }

    [Fact]
    public void An_email_with_no_references_is_placed_by_the_one_email_it_says_it_answers() =>
        Assert.Equal(["<a@x>", "<b@x>"], MailThread.Seen("<b@x>", null, "<a@x>")!.Answer()!.Answers);

    [Fact]
    public void An_email_whose_own_id_is_not_known_cannot_be_answered_in_its_thread()
    {
        Assert.Null(MailThread.Seen(null, null, null));
        Assert.Null(MailThread.Seen("no brackets", "<a@x>", null)!.Answer());
    }

    [Fact]
    public void Only_ids_are_taken_from_what_a_stranger_wrote_in_a_header()
    {
        var seen = MailThread.Seen("<a@x>\r\nBcc: <sam@example.com>", $"junk <b@x> <with space@x> <{new string('y', 1000)}@x> <b@x>", null)!;
        Assert.Equal("<a@x>", seen.MessageId);
        Assert.Equal(["<b@x>"], seen.Answers);
    }

    [Fact]
    public void A_very_long_thread_keeps_its_first_email_and_its_latest()
    {
        var seen = MailThread.Seen("<last@x>", string.Join(' ', Enumerable.Range(0, 100).Select(i => $"<{i}@x>")), null)!;
        var answers = seen.Answer()!.Answers;
        Assert.Equal(MailThread.Most, answers.Count);
        Assert.Equal(("<0@x>", "<99@x>", "<last@x>"), (answers[0], answers[^2], answers[^1]));
    }
}
