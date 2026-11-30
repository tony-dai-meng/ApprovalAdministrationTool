using System;
using System.Collections.Generic;
using ApprovalAdministrationTool.Services;

namespace ApprovalAdministrationTool
{
    /// <summary>The tool's settings, saved by XrmToolBox's SettingsManager (Settings\ApprovalAdministrationTool.xml).</summary>
    /// <remarks>
    /// This class must be XML serializable
    /// </remarks>
    public class Settings
    {
        public string LastUsedOrganizationWebappUrl { get; set; }

        /// <summary>
        /// The application (client) ID of the Entra ID app registration Reassign signs in with to get a token for the Teams
        /// Approvals API. Asked for the first time Reassign is used.
        /// </summary>
        public string TeamsApprovalsClientId { get; set; }

        /// <summary>
        /// The Teams Approvals sign-in (MSAL token cache, including the refresh token), encrypted with Windows DPAPI for the
        /// current Windows user and base64-encoded. Tried first next session; the sign-in window opens only if it fails.
        /// </summary>
        public string TeamsApprovalsTokenCache { get; set; }

        /// <summary>The admin's default reminder email subject, with placeholders such as [Title]; null for the tool's own.</summary>
        public string ReminderSubject { get; set; }

        /// <summary>The admin's default reminder email message (line breaks as "\n"), with placeholders; null for the tool's own.</summary>
        public string ReminderMessage { get; set; }

        /// <summary>
        /// Rows assigned to the admin for an action and not yet given back. Each is added just before the row is assigned
        /// and removed once it is back with its owner, so anything left here (XrmToolBox closed or crashed mid-action) is
        /// offered back the next time the tool connects to that environment.
        /// </summary>
        public List<BorrowedRow> BorrowedRows { get; set; } = new List<BorrowedRow>();

        /// <summary>
        /// Actions on several approvals that are under way: written before the first one is acted on, each item marked as
        /// it starts and ends, and removed when the batch finishes. One left here (XrmToolBox closed or crashed in the
        /// middle) is offered the next time the tool connects to that environment, to try the ones not done again.
        /// </summary>
        public List<ActionBatch> Batches { get; set; } = new List<ActionBatch>();
    }

    /// <summary>An action on several approvals and everything needed to do it again (see <see cref="Settings.Batches"/>).</summary>
    public class ActionBatch
    {
        public string OrganizationUrl { get; set; }
        public ApprovalAction Action { get; set; }
        public DateTime StartedOn { get; set; }
        public string Comments { get; set; }

        /// <summary>Reassign: who to.</summary>
        public Guid NewApproverId { get; set; }
        public string NewApproverName { get; set; }
        public string NewApproverEmail { get; set; }

        /// <summary>Remind: the email's subject and message templates, and the sender's name for [Sender].</summary>
        public string Subject { get; set; }
        public string Message { get; set; }
        public string Sender { get; set; }

        public List<BatchItem> Items { get; set; } = new List<BatchItem>();
    }

    public enum BatchItemState { Waiting, Started, Done, Failed }

    /// <summary>One approval (request) in an <see cref="ActionBatch"/>.</summary>
    public class BatchItem
    {
        public Guid ApprovalId { get; set; }

        /// <summary>The approver's request acted on; empty for Cancel, which acts on the approval.</summary>
        public Guid RequestId { get; set; }

        /// <summary>How it is shown: the approval's title, the approver and the response.</summary>
        public string Title { get; set; }

        /// <summary>Approve, Reject or Respond: the response sent.</summary>
        public string Response { get; set; }

        public BatchItemState State { get; set; }

        /// <summary>Why it failed, or a warning it ended with.</summary>
        public string Result { get; set; }
    }

    /// <summary>A row the tool assigned to the admin for an action (see <see cref="Settings.BorrowedRows"/>).</summary>
    public class BorrowedRow
    {
        public string OrganizationUrl { get; set; }
        public string EntityName { get; set; }
        public Guid RowId { get; set; }
        public string Title { get; set; }
        public string OwnerEntityName { get; set; }
        public Guid OwnerId { get; set; }
        public string OwnerName { get; set; }
        public Guid BorrowerId { get; set; }
        public DateTime BorrowedOn { get; set; }
    }
}
