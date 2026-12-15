namespace VoiceReset.Api.Recovery;

/// <summary>
/// What the backend tells the model after a tool call: a stable status and what the agent may
/// truthfully say next. It never carries whether an account exists, a code, a token or a password.
/// </summary>
public sealed record ToolOutcome(string Status, string Guidance, bool EndCall = false)
{
    public static readonly ToolOutcome NeedIdentifier = new(
        "need_identifier",
        "You did not get a usable account identifier. Ask the caller to say it again, one character at a time, or to key it in and press pound. Nothing was started.");

    /// <summary>The model said the caller has not confirmed the identifier it heard. Nothing was started.</summary>
    public static readonly ToolOutcome ConfirmIdentifier = new(
        "confirm_identifier",
        "Nothing was started. Read the identifier back to the caller one character at a time and ask if it is right. "
        + "When they say yes, call start_recovery again with caller_confirmed true. If they say no, ask them to say each letter with a word or to use the keypad.");

    public static ToolOutcome CodeSent(int codeLength) => new(
        "code_sent",
        $"Say: if that account can be recovered this way, a {codeLength}-digit verification code is on its way to the account's registered inbox. "
        + "Ask the caller to open that inbox and read the code aloud, or enter it on the keypad. It lasts about two minutes. A rule for you, not something to tell the caller: do not say any digit of the code yourself. "
        + "Never say whether the account exists.");

    public static ToolOutcome NeedFullCode(int codeLength) => new(
        "need_full_code",
        $"That was not a complete {codeLength}-digit code, so nothing was submitted and no attempt was used. Discard those digits, ask the caller to read all {codeLength} digits again from the first one, and submit only that new reading. A rule for you, not something to tell the caller: do not say any digit of the code yourself.");

    public static readonly ToolOutcome Verified = new(
        "verified",
        "The code was accepted. Ask whether the caller can open a web browser now. If yes, call request_reset_link. If not, call escalate with reason browser_inaccessible.");

    public static ToolOutcome WrongCode(int? attemptsRemaining) => new(
        "wrong_code",
        "That code did not match. "
        + (attemptsRemaining == 1 ? "One more try is left. " : string.Empty)
        + "Tell the caller it did not match and ask them to try again: check the newest message in the inbox, then read the code aloud or enter it on the keypad. A rule for you, not something to tell the caller: do not say any digit of the code yourself.");

    public static readonly ToolOutcome CodeExpired = new(
        "code_expired",
        "That code has expired. Offer to send a new one. If the caller agrees, call resend_code.");

    public static readonly ToolOutcome LinkSent = new(
        "link_sent",
        "A secure reset link was sent to the same inbox. Ask the caller to open it in their browser and type the new password there, privately. "
        + "Never ask for, repeat or discuss any password. The link lasts ten minutes. Then wait quietly: you will be told when the reset completes.");

    public static readonly ToolOutcome ResetPending = new(
        "reset_pending",
        "The reset has not completed yet. Tell the caller to take their time. Do not say it succeeded or failed.");

    /// <summary>
    /// The reason comes from this fixed list, chosen by the backend's rejection code. The
    /// backend's own description is shown on the reset form only: free text from another system
    /// could quote what was typed, so none of it reaches the model.
    /// </summary>
    public static ToolOutcome PolicyRejected(string violationCode) => new(
        "policy_rejected",
        $"The reset form did not accept the new password: {PolicyReason(violationCode)} Ask the caller to choose a different one in the browser form. Do not ask what they typed.");

    private static string PolicyReason(string violationCode) => violationCode.ToLowerInvariant().Replace('-', '_').Replace('.', '_') switch
    {
        "too_short" => "It was too short.",
        "too_long" => "It was too long.",
        "needs_letter_and_digit" => "It needs at least one letter and one number.",
        "contains_account" => "It must not contain the account identifier.",
        "reused" or "previously_used" => "It has been used before.",
        _ => "It did not meet the password rules shown on the form.",
    };

    public static readonly ToolOutcome UnlockPending = new(
        "confirmation_pending",
        "The reset system has the request but has not issued a complete confirmation yet. Say you are still waiting for confirmation. Do not say it succeeded.");

    public static readonly ToolOutcome StatusUnknown = new(
        "status_unknown",
        "The reset system did not answer, so the result is unknown. Say you cannot confirm it yet and will check again. Do not say it succeeded or failed.");

    public static readonly ToolOutcome ServiceUnavailable = new(
        "service_unavailable",
        "The recovery system did not answer, and nothing changed. Apologise, and offer to try once more or to open a support ticket (call escalate).");

    public static readonly ToolOutcome CancelUnconfirmed = new(
        "cancel_unconfirmed",
        "The cancellation could not be confirmed. Say plainly that the link already sent may still work until it expires, and that this request stays open until that is known.");

    public static ToolOutcome NotAvailable(RecoveryState state) => new(
        "not_available",
        "That step is not available now and nothing changed. " + state switch
        {
            RecoveryState.CollectingIdentifier => "First ask for the account identifier and call start_recovery.",
            RecoveryState.CodeSent => "The caller still needs to read out the verification code; call submit_verification_code with all of its digits.",
            RecoveryState.Verified => "Call request_reset_link, or escalate if the caller cannot use a browser.",
            RecoveryState.LinkSent => "The caller is completing the reset in the browser; wait, or call check_reset_status.",
            _ => "This request is closed.",
        });

    /// <summary>
    /// The ticket service's answer goes into what the agent is told, so only a short plain
    /// reference is passed on. Anything else is recorded but never quoted.
    /// </summary>
    private static bool IsQuotable(string reference) =>
        reference.Length is > 0 and <= 40
        && char.IsAsciiLetterOrDigit(reference[0])
        && reference.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '#' or '-');

    public static ToolOutcome Closed(RecoverySession session)
    {
        var ticket = session.TicketReference is { } reference && IsQuotable(reference)
            ? $" Support ticket {reference} records this."
            : " Do not quote a ticket number.";

        var text = session.State switch
        {
            RecoveryState.ResetConfirmed =>
                "The reset system confirmed the password reset with a receipt"
                + (session.Unlocked ? ", and the account is unlocked." : ".")
                + " Tell the caller it is done." + ticket,
            RecoveryState.VerificationExhausted =>
                "Verification failed too many times, so this recovery is closed. It has been escalated for follow-up; nobody is on the line now and you must not suggest otherwise." + ticket,
            RecoveryState.LinkExpired =>
                "The reset link expired before the reset was completed. The password was not changed. The caller can call back to start again." + ticket,
            RecoveryState.Escalated =>
                "This has been escalated to the help desk for follow-up. Nobody is on the line now and you must not suggest otherwise or promise a time." + ticket,
            RecoveryState.Cancelled =>
                "The recovery was cancelled at the caller's request. The password was not changed by this call." + ticket,
            RecoveryState.Unconfirmed =>
                "The result could not be confirmed. Say honestly that you do not know whether the password was changed, and that it has been passed to the help desk to check." + ticket,
            _ => "This request is closed." + ticket,
        };

        var ending = session.TicketReference is { } quoted && IsQuotable(quoted)
            ? " Read that ticket reference to the caller one character at a time, then ask: would you like me to repeat that? Then stop and wait for their answer."
                + " When they have answered, repeat the reference if they asked for it, then say the word goodbye and call end_call. Say nothing after the goodbye."
            : " Then say goodbye once and call end_call. Say nothing after the goodbye.";
        return new ToolOutcome(StatusFor(session.State), text + ending, EndCall: true);
    }

    private static string StatusFor(RecoveryState state) => state switch
    {
        RecoveryState.ResetConfirmed => "reset_confirmed",
        RecoveryState.VerificationExhausted => "verification_exhausted",
        RecoveryState.LinkExpired => "link_expired",
        RecoveryState.Escalated => "escalated",
        RecoveryState.Cancelled => "cancelled",
        RecoveryState.Unconfirmed => "unconfirmed",
        _ => "closed",
    };
}
