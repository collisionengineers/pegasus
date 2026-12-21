using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.Net.Http.Headers;
using Pegasus.Core.AiWork;
using Pegasus.Core.Actors;
using Pegasus.Core.Address;
using Pegasus.Core.Assessment;
using Pegasus.Core.Cases;
using Pegasus.Core.Documents;
using Pegasus.Core.Identity;
using Pegasus.Core.ImageIntake;
using Pegasus.Core.Lifecycle;
using Pegasus.Core.Operations;
using Pegasus.Core.Reports;
using Pegasus.Core.Vehicle;
using Pegasus.Core.Workflow;
using Pegasus.Infrastructure.Glass;
using Pegasus.Web.Presentation;
using Pegasus.Infrastructure.Email;
using EstimateVatLabels = Pegasus.Web.Presentation.CaseWorkspaceLabels.EstimateVat;
using GlassLabels = Pegasus.Web.Presentation.CaseWorkspaceLabels.GlassSession;
using FrameLabels = Pegasus.Web.Presentation.CaseWorkspaceLabels.Frame;
using Labels = Pegasus.Web.Presentation.OperatorLabels;
using EditorLabels = Pegasus.Web.Presentation.CaseWorkspaceLabels.Editors;

namespace Pegasus.Web.Pages.Cases;

/// <summary>
/// The Decisions section's members: the unroadworthy reason wordings and
/// the Principal's salvage matrix. Moved out of Details.cshtml.cs unchanged
/// so the section has its own file.
/// (#1730).
/// </summary>
public sealed partial class DetailsModel
{
    /// <summary>
    /// The unroadworthy reason wordings offered on every Case (v28 P15):
    /// the bank's, in the order they were added.
    /// </summary>
    public IReadOnlyList<string> UnroadworthyReasonWordings { get; private set; } = [];

    /// <summary>
    /// The salvage matrix of this Case's Principal (15 December 2026), read
    /// while the Engineer sections edit so the page can show the matrix's
    /// figure before Save; null when the Principal has none.
    /// </summary>
    public SalvageMatrix? PrincipalSalvageMatrix { get; private set; }

    /// <summary>
    /// Whether the salvage value the box opens with is still the matrix's to
    /// fill: empty, or recorded by a system fill (<see cref="SalvageMatrixFillPolicy"/>).
    /// </summary>
    public bool SalvageMatrixFollows =>
        PrincipalSalvageMatrix is not null
        && ShownAssessment(AssessmentVocabulary.SalvageValue) is var shown
        && (shown is null || AssessmentPolicy.FillLands(shown.RecordedByKind, shown.RecordedBy));
}
