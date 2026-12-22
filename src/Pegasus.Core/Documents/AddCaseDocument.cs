using Pegasus.Core.Assessment;
using Pegasus.Core.Identity;

namespace Pegasus.Core.Documents;

/// <summary>
/// Files a document on a Case. One filed as an Audit report is marked as an
/// original report by the same act, so its own bytes are read before the
/// store's transaction opens, as <see cref="MarkAsOriginalReport"/> reads a
/// filed document; any other type reads nothing.
/// </summary>
public sealed class AddCaseDocument(IAddCaseDocumentStore store, IReadOriginalReport originalReport) : IAddCaseDocument
{
    private readonly IAddCaseDocumentStore _store =
        store ?? throw new ArgumentNullException(nameof(store));

    private readonly IReadOriginalReport _originalReport =
        originalReport ?? throw new ArgumentNullException(nameof(originalReport));

    public Task<AddCaseDocumentResult?> FindReplayAsync(
        AddCaseDocumentCommand command,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        return _store.FindReplayAsync(command, cancellationToken);
    }

    public async Task<AddCaseDocumentResult> ExecuteAsync(
        AddCaseDocumentCommand command,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        StaffAuthorization.Require(command.Actor, StaffAccessRight.PerformCasework);
        var read = command.SemanticRole == DocumentSemanticRole.AuditReport
            ? await _originalReport.ForContentAsync(
                command.FileName, command.MediaType, command.Content, cancellationToken)
            : null;
        return await _store.AddAsync(command, read, cancellationToken);
    }
}
