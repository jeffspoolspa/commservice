using SharedKernel;

namespace Application;

public static class Errors
{
    public static readonly Error KeyRequired =
        Error.Problem("idempotency_key_required", "every send carries an Idempotency-Key header of at most 200 characters");

    public static readonly Error KeyReused =
        Error.Conflict("idempotency_mismatch", "this Idempotency-Key was already used for a different send");

    public static readonly Error InProgress =
        Error.Conflict("in_progress", "the first request under this Idempotency-Key is still running");

    public static readonly Error NotFound = Error.NotFound("not_found", "no such communication");

    public static readonly Error NoRecording = Error.NotFound("no_recording", "there is no recording of this communication");

    /// <summary>Never guessed: the purpose picks the sender, and decides which unsubscribes apply.</summary>
    public static readonly Error PurposeRequired = Invalid("purpose is required: transactional or marketing");

    public static readonly Error ContactPointRequired = Invalid("name one contact point: phone or email");

    public static Error Invalid(string what) => Error.Problem("invalid_request", what);
}
