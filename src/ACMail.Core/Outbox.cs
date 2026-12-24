namespace ACMail.Core;

/// <summary>
/// Sends messages and keeps drafts on Domino. Work is saved on this computer first and only
/// removed once Domino has it, so nothing written is lost by a crash or a dropped connection.
/// </summary>
public sealed class Outbox(DominoClient domino, MailStore store, string me)
{
    /// <summary>Sends once. It is never repeated on its own, since that could deliver the message twice.</summary>
    public Task SendAsync(Draft draft, CancellationToken ct) => PutAsync(draft, true, ct);

    /// <summary>Puts a draft on Domino, where Notes can see it too.</summary>
    public Task SaveAsync(Draft draft, CancellationToken ct) => PutAsync(draft, false, ct);

    private async Task PutAsync(Draft draft, bool send, CancellationToken ct)
    {
        var mail = draft.Mail.WithoutRepeats();
        // Always a new document: the people on a message are only sure to be right when the draft is made with them.
        var unid = await domino.CreateDraftAsync(me, mail, ct);
        try { await domino.WriteDraftAsync(unid, me, mail, send, ct); }
        catch (DominoException e) when (send && e.Problem == DominoProblem.Unreachable)
        {
            throw new DominoException(DominoProblem.Unreachable, "Domino didn't confirm that your message was sent. Check Sent before you send it again.");
        }
        catch (DominoException)
        {
            await TryDeleteAsync(unid, ct);
            throw;
        }
        store.RemoveDraft(draft.Id);
        if (draft.Unid != null) await TryDeleteAsync(draft.Unid, ct);
    }

    /// <summary>Removes a copy that has been replaced. If that fails, an extra draft is left behind, which does no harm.</summary>
    private async Task TryDeleteAsync(string unid, CancellationToken ct)
    {
        try { await domino.SetDeletedAsync([unid], true, ct); }
        catch (DominoException) { }
    }
}
