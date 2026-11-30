using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Forms;
using ApprovalAdministrationTool.Controls;
using ApprovalAdministrationTool.Models;
using ApprovalAdministrationTool.Services;
using McTools.Xrm.Connection;
using Microsoft.Identity.Client;
using Microsoft.Xrm.Sdk;
using XrmToolBox.Extensibility;

namespace ApprovalAdministrationTool
{
    /// <summary>
    /// The tool's main screen. It owns the connection and settings, runs Dataverse work through WorkAsync and hands the
    /// results to the child controls, which only display data.
    /// </summary>
    public partial class ApprovalAdminControl : PluginControlBase
    {
        private Settings settings;
        private bool showLogicalNames; // grid headers start on friendly (display) names
        private string activeFilterXml = ApprovalQuery.DefaultFilter; // the <filter> used by loads and Refresh (last one Run)
        private AdminAccess adminAccess;   // who is connected and whether they are a System Administrator (per connection)
        private string accessProblem;      // why the role check could not be done, if it failed
        private bool leftoversOffered;     // rows left with the admin are offered back once per connection
        private bool unfinishedOffered;    // and a batch cut short is offered to finish, once per connection
        private readonly object settingsLock = new object(); // settings are saved from worker threads too (borrowed rows)
        private int flowVersion;           // which preview a flow chart being loaded belongs to
        private ProfilePhotos profilePhotos = new ProfilePhotos(); // per connection
        private Guid? tenantId;            // the connection's tenant, once looked up

        /// <summary>Shown under the action buttons when the connected user is not a System Administrator.</summary>
        internal const string NotAdministratorReason = "You must be a System Administrator for this environment to use these functions.";

        public ApprovalAdminControl()
        {
            InitializeComponent();

            // Toolbar icons from the Windows icon font; the buttons keep their text if it is missing.
            if (SymbolIcons.Create(SymbolIcons.Refresh, 20, toolStripMenu.ForeColor) is var refresh && refresh != null) (tsbRefresh.Image, tsbRefresh.DisplayStyle) = (refresh, ToolStripItemDisplayStyle.Image);
            if (SymbolIcons.Create(SymbolIcons.Search, 16, toolStripSearch.ForeColor) is var search && search != null) (tslSearchIcon.Image, tslSearchIcon.DisplayStyle) = (search, ToolStripItemDisplayStyle.Image);
            TextBoxCueBanner.Set(tstSearch.TextBox, "Search all columns");

            // Query panel (hidden until "Modify query"); its fixed part is refreshed after each load.
            queryEditor.SetQueryParts(ApprovalQuery.Prefix(ApprovalColumns.All.Where(column => !ApprovalColumns.Calculated.ContainsKey(column))), ApprovalQuery.Suffix);
            queryEditor.FilterXml = activeFilterXml;
            queryEditor.RunRequested += QueryEditor_RunRequested;
            dataGridControl1.FiltersChanged += (sender, e) => queryEditor.SetGridFilters(dataGridControl1.FetchXmlForGridFilters());
            dataGridControl1.PreviewApprovalChanged += (sender, e) =>
            {
                ShowPreview();
                UpdateActionButtons();
            };
            dataGridControl1.CheckedApprovalsChanged += (sender, e) => UpdateActionButtons();
            UpdateActionButtons();
        }

        /// <summary>The ticked approvals, or the selected one if none are ticked and it is still open.</summary>
        private List<Guid> ChosenApprovals()
        {
            var ids = dataGridControl1.CheckedApprovalIds.ToList();
            if (ids.Count == 0 && dataGridControl1.PreviewApprovalId is Guid current && dataGridControl1.IsOpen(current)) ids.Add(current);
            return ids;
        }

        /// <summary>
        /// The actions can be clicked when an open approval is chosen, and only by a System Administrator (otherwise all
        /// are off, with the reason under them). Custom responses get one Action button instead of Approve and Reject.
        /// </summary>
        private void UpdateActionButtons()
        {
            actionPanel1.DisabledReason = accessProblem != null ? "Could not check your security roles, so the actions are off: " + accessProblem
                : adminAccess != null && !adminAccess.IsSystemAdministrator ? NotAdministratorReason : null;
            var chosen = ChosenApprovals();
            actionPanel1.ActionsEnabled = chosen.Count > 0;
            actionPanel1.CustomResponses = chosen.Any(id => dataGridControl1.FindApproval(id) is System.Data.DataRow row && row.Table.Columns.Contains(ApprovalColumns.ModelType)
                && row[ApprovalColumns.ModelType] is string modelType && ApprovalColumns.CustomResponseModelTypes.Contains(modelType));
        }

        /// <summary>Renders the approval to preview (its details Markdown as HTML) in the pane on the right.</summary>
        private void ShowPreview()
        {
            var id = dataGridControl1.PreviewApprovalId;
            var row = id.HasValue ? dataGridControl1.FindApproval(id.Value) : null;
            if (row == null)
            {
                webContentControl1.ShowMessage("Select an approval to see its details.");
                return;
            }

            string Text(string column) => row.Table.Columns.Contains(column + ApprovalColumnValues.FriendlySuffix) ? row[column + ApprovalColumnValues.FriendlySuffix] as string
                : row.Table.Columns.Contains(column) ? row[column] as string : null;
            var subtitle = string.Join("  ·  ", new[]
            {
                Text("ownerid") is string owner && owner.Length > 0 ? "Requested by " + owner : null,
                Text("statuscode"),
                Text(ApprovalColumns.CurrentlyWith) is string with && with.Length > 0 ? "With " + with : null,
            }.Where(part => !string.IsNullOrEmpty(part)));
            webContentControl1.ShowApproval(Text("msdyn_flow_approval_title"), subtitle, Text(ApprovalColumns.Details));
            LoadFlowChart(id.Value);
        }

        // ---------------------------------------------------------------- flow chart

        /// <summary>
        /// Draws the previewed approval's flow chart in the background: first with initials (or Dataverse images), then with
        /// Microsoft 365 photos if the saved sign-in can read them (never asks). A chart no longer previewed is dropped.
        /// </summary>
        private async void LoadFlowChart(Guid approvalId)
        {
            var version = ++flowVersion;
            var service = Service;
            if (service == null) return;
            try
            {
                var flow = await Task.Run(() => new ApprovalFlowService(service).Load(approvalId));
                var photos = profilePhotos;
                void Show() => webContentControl1.ShowFlow(ApprovalFlowHtml.Render(flow, person => photos.Find(person.EntraObjectId) ?? person.DataverseImage));
                if (version != flowVersion) return;
                Show();
                var ids = flow.Everyone.Select(person => person.EntraObjectId).ToList();
                if (photos.HasAll(ids) || !(await GetGraphTokenSilentlyAsync(service) is string token)) return;
                await photos.LoadAsync(ids, token);
                if (version == flowVersion) Show();
            }
            catch (Exception ex)
            {
                if (version == flowVersion) webContentControl1.ShowFlow("<p class=\"empty\">Could not load who this approval went to: " + System.Net.WebUtility.HtmlEncode(ex.Message) + "</p>");
            }
        }

        private TeamsApprovalsAuth Auth(Guid tenant) =>
            new TeamsApprovalsAuth(string.IsNullOrEmpty(settings.TeamsApprovalsClientId) ? TeamsApprovalsAuth.DefaultClientId : settings.TeamsApprovalsClientId, tenant, settings, SaveSettings);

        /// <summary>A Microsoft Graph token from the saved Teams Approvals sign-in, or null (never shows a sign-in window).</summary>
        private async Task<string> GetGraphTokenSilentlyAsync(IOrganizationService service)
        {
            if (string.IsNullOrEmpty(settings?.TeamsApprovalsTokenCache)) return null;
            tenantId = tenantId ?? await Task.Run(() => new ApprovalActionService(service).GetEnvironment().TenantId);
            return await Auth(tenantId.Value).GetTokenSilentlyAsync(ProfilePhotos.GraphResource, ConnectionDetail?.UserName);
        }

        private void SaveSettings()
        {
            lock (settingsLock) SettingsManager.Instance.Save(GetType(), settings);
        }

        /// <summary>
        /// Writes each row the tool assigns to the admin into <see cref="Settings.BorrowedRows"/> (saved at once) and removes
        /// it once it is back, so rows left behind by an action that never finished can be given back later.
        /// </summary>
        private sealed class SettingsJournal : IBorrowJournal
        {
            private readonly ApprovalAdminControl control;
            private readonly string organizationUrl;

            public SettingsJournal(ApprovalAdminControl control, string organizationUrl) => (this.control, this.organizationUrl) = (control, organizationUrl);

            public void Borrowed(EntityReference row, EntityReference owner, UserOption borrower, string title) => Change(rows =>
            {
                rows.RemoveAll(saved => saved.RowId == row.Id);
                rows.Add(new BorrowedRow
                {
                    OrganizationUrl = organizationUrl,
                    EntityName = row.LogicalName,
                    RowId = row.Id,
                    Title = title,
                    OwnerEntityName = owner.LogicalName ?? "systemuser",
                    OwnerId = owner.Id,
                    OwnerName = owner.Name,
                    BorrowerId = borrower.Id,
                    BorrowedOn = DateTime.UtcNow,
                });
                return true;
            });

            public void Returned(EntityReference row) => Change(rows => rows.RemoveAll(saved => saved.RowId == row.Id) > 0);

            /// <summary>Changes the saved rows and saves them if it says so.</summary>
            private void Change(Func<List<BorrowedRow>, bool> change)
            {
                lock (control.settingsLock)
                {
                    if (change(control.settings.BorrowedRows)) SettingsManager.Instance.Save(control.GetType(), control.settings);
                }
            }
        }

        /// <summary>
        /// Rows an earlier action assigned to the admin in this environment and never gave back (XrmToolBox closed
        /// mid-action): offered back once per connection, after the approvals load.
        /// </summary>
        /// <returns>True if it started giving rows back (it reloads the approvals when done).</returns>
        private bool OfferLeftovers()
        {
            if (leftoversOffered || settings?.BorrowedRows == null || Service == null) return false;
            List<BorrowedRow> leftovers;
            lock (settingsLock) leftovers = settings.BorrowedRows.Where(row => string.Equals(row.OrganizationUrl, ConnectionDetail?.WebApplicationUrl, StringComparison.OrdinalIgnoreCase)).ToList();
            leftoversOffered = true;
            if (leftovers.Count == 0) return false;

            const string caption = "Give back borrowed rows";
            var list = string.Join("\n", leftovers.Take(10).Select(row => "• " + (row.Title ?? row.RowId.ToString())
                + (row.EntityName == ApprovalColumns.EntityName ? " (the approval)" : " (an approval request)")
                + ", from " + (row.OwnerName ?? "its owner") + ", " + row.BorrowedOn.ToLocalTime().ToString("g")))
                + (leftovers.Count > 10 ? "\n• and " + (leftovers.Count - 10) + " more" : string.Empty);
            if (MessageBox.Show("An earlier action did not finish (XrmToolBox may have closed in the middle), so " + (leftovers.Count == 1 ? "this row was" : "these rows were")
                + " left assigned to you:\n\n" + list + "\n\nGive them back to their owners now? Rows someone else has taken since are left as they are.",
                caption, MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return false;

            WorkAsync(new WorkAsyncInfo
            {
                Message = "Giving rows back...",
                Work = (worker, args) =>
                {
                    var actions = new ApprovalActionService(Service);
                    args.Result = leftovers.Select(row =>
                    {
                        var what = row.Title ?? row.RowId.ToString();
                        try
                        {
                            var result = actions.GiveBackLeftover(new EntityReference(row.EntityName, row.RowId), new EntityReference(row.OwnerEntityName ?? "systemuser", row.OwnerId) { Name = row.OwnerName }, row.BorrowerId);
                            lock (settingsLock) settings.BorrowedRows.RemoveAll(saved => saved.RowId == row.RowId);
                            return what + ": " + result;
                        }
                        catch (Exception ex)
                        {
                            return what + ": not given back (" + ex.Message + ")";
                        }
                    }).ToList();
                    SaveSettings();
                },
                PostWorkCallBack = args =>
                {
                    if (args.Error != null)
                    {
                        ShowErrorDialog(args.Error, caption);
                        return;
                    }

                    MessageBox.Show(string.Join("\n", (List<string>)args.Result), caption, MessageBoxButtons.OK, MessageBoxIcon.Information);
                    ExecuteMethod(LoadApprovals);
                },
            });
            return true;
        }

        // ---------------------------------------------------------------- actions

        /// <summary>
        /// An action panel button: acts on the chosen approvals. Looks up what can be acted on, asks for the comment (and
        /// more), gets a Teams Approvals token as the person using the tool, does it and reloads.
        /// </summary>
        private void actionPanel1_ActionRequested(object sender, ApprovalAction action)
        {
            var ids = ChosenApprovals();
            var problem = ids.Count == 0 ? "Tick the approvals (or select one) first." : actionPanel1.DisabledReason;
            if (problem != null) MessageBox.Show(problem, action.ToString(), MessageBoxButtons.OK, ids.Count == 0 ? MessageBoxIcon.Information : MessageBoxIcon.Warning);

            // XrmToolBox needs a named method (not a lambda) here, so it can run it again after asking for a connection.
            else ExecuteMethod(FindTargets, Tuple.Create(action, ids));
        }

        /// <summary>What an action can apply to, looked up in Dataverse.</summary>
        private sealed class ActionTargets
        {
            public EnvironmentInfo Environment { get; set; }
            public List<PendingRequest> Requests { get; set; }
            public List<OpenApproval> Approvals { get; set; }
            public List<UserOption> People { get; set; }
        }

        private void FindTargets(Tuple<ApprovalAction, List<Guid>> choice)
        {
            var (action, ids) = choice;
            WorkAsync(new WorkAsyncInfo
            {
                Message = action == ApprovalAction.Reassign ? "Finding approvers and people..." : "Checking the approvals...",
                Work = (worker, args) =>
                {
                    var actions = new ApprovalActionService(Service);
                    args.Result = new ActionTargets
                    {
                        Environment = actions.GetEnvironment(),
                        Requests = action == ApprovalAction.Cancel ? null : actions.GetPendingRequests(ids),
                        Approvals = action == ApprovalAction.Cancel ? actions.GetOpenApprovals(ids) : null,
                        People = action == ApprovalAction.Reassign ? actions.GetPeople() : null,
                    };
                },
                PostWorkCallBack = args =>
                {
                    if (args.Error != null)
                    {
                        ShowErrorDialog(args.Error, action.ToString());
                        return;
                    }

                    var targets = (ActionTargets)args.Result;

                    // The request's lookup to its approval carries no name, so use the titles shown in the grid.
                    targets.Requests?.ForEach(request => request.ApprovalTitle = GridTitle(request.ApprovalId));
                    if (action == ApprovalAction.Reassign) ChooseAndReassign(ids, targets);
                    else if (action == ApprovalAction.Cancel) ChooseAndCancel(ids, targets);
                    else ChooseAndRespond(action, ids, targets);
                },
            });
        }

        private string GridTitle(Guid approvalId) => dataGridControl1.FindApproval(approvalId)?["msdyn_flow_approval_title"] is string title && title.Length > 0 ? title : approvalId.ToString();

        private static string Quantity(IReadOnlyCollection<string> titles) => titles.Count == 1 ? "\"" + titles.First() + "\"" : titles.Count + " approvals";

        private static string Quantity(List<PendingRequest> requests) => Quantity(requests.GroupBy(request => request.ApprovalId).Select(group => group.First().ApprovalTitle).ToList());

        /// <summary>The chosen approvals none of <paramref name="found"/> belong to, with the reason.</summary>
        private List<string> Skipped(List<Guid> ids, IEnumerable<Guid> found, string reason) => ids.Except(found).Select(id => GridTitle(id) + reason).ToList();

        private static string Describe(PendingRequest request) => request.ApprovalTitle + "  —  " + (request.Approver.Name ?? request.Approver.Id.ToString());

        private static void Tell(string text, string caption) => MessageBox.Show(text, caption, MessageBoxButtons.OK, MessageBoxIcon.Information);

        private void ChooseAndReassign(List<Guid> ids, ActionTargets targets)
        {
            var requests = targets.Requests;
            if (requests.Count == 0)
            {
                Tell("None of the chosen approvals is waiting on anyone, so there is nothing to reassign.", "Reassign");
                return;
            }

            using (var dialog = new ReassignDialog(requests, Skipped(ids, requests.Select(r => r.ApprovalId), string.Empty), targets.People))
            {
                if (dialog.ShowDialog(this) != DialogResult.OK) return;
                var (newApprover, comments) = (dialog.NewApprover, dialog.Comments);
                var batch = NewBatch(ApprovalAction.Reassign, comments);
                (batch.NewApproverId, batch.NewApproverName, batch.NewApproverEmail) = (newApprover.Id, newApprover.Name, newApprover.Email);
                Run(batch, targets.Environment, Add(batch, dialog.SelectedRequests.Where(request => request.Approver.Id != newApprover.Id), // those already in the steps are refused with the reason
                    request => request.ApprovalTitle + " (" + request.Approver.Name + ")"));
            }
        }

        /// <summary>
        /// Approve or Reject answer the chosen requests; custom-response approvals among them get a dropdown (starting on the
        /// response named like the button, if any). Action (Respond) gives every approval a dropdown with nothing picked,
        /// and the window's button names the response picked. Remind opens its own window (see <see cref="Remind"/>).
        /// </summary>
        private void ChooseAndRespond(ApprovalAction action, List<Guid> ids, ActionTargets targets)
        {
            var requests = targets.Requests;
            var (remind, act) = (action == ApprovalAction.Remind, action == ApprovalAction.Respond);
            var name = action.ToString(); // also the answer Teams expects for Approve and Reject
            var skipped = Skipped(ids, requests.Select(r => r.ApprovalId), " (not waiting on anyone)");
            if (requests.Count == 0)
            {
                Tell(remind ? "None of the chosen approvals is waiting on anyone, so there is no one to remind."
                    : "None of the chosen approvals is waiting on anyone, so there is nothing to " + (act ? "respond to" : name.ToLowerInvariant()) + ":\n" + string.Join("\n", skipped),
                    act ? "Action" : name);
                return;
            }

            // An approval waiting on several people: choose whose request to answer.
            var items = requests.Select(request => new RespondDialog.Item(request, Describe(request), remind || requests.Count(other => other.ApprovalId == request.ApprovalId) == 1,
                act ? request.Choices : !remind && request.IsCustom ? request.Choices : null, act ? null : name));
            var notes = requests.Where(request => request.WaitsForAll && request.ResponseSummary != null).GroupBy(request => request.ApprovalId)
                .Select(group => "Everyone must respond to \"" + group.First().ApprovalTitle + "\": " + group.First().ResponseSummary + ".").ToList();
            if (remind)
            {
                Remind(items, skipped, notes, targets);
                return;
            }

            var dialog = act
                ? new RespondDialog("Respond to " + Quantity(requests), "Respond", "The response picked is sent from your own sign-in, in place of the approver's. It cannot be undone.", "Respond for", items, skipped, notes)
                : new RespondDialog(name + " " + Quantity(requests), name, "The response is sent from your own sign-in, in place of the approver's. It cannot be undone."
                    + (requests.Any(request => request.IsCustom) ? " Approvals with custom responses get the response picked for them." : string.Empty), name + " for", items, skipped, notes);
            using (dialog)
            {
                if (act) (dialog.ResponseHeading, dialog.ButtonNamesResponse) = ("Response", true);
                dialog.Comments = (act ? "Answered" : action == ApprovalAction.Approve ? "Approved" : "Rejected") + " by " + AdminName + " (administrator) on the approver's behalf, using PA Approval Admin Tool.";
                if (dialog.ShowDialog(this) != DialogResult.OK) return;
                var comments = dialog.Comments;
                var chosen = dialog.Selected<PendingRequest>();
                var answers = chosen.ToDictionary(request => request, request => act || request.IsCustom ? dialog.Response(request) : name);
                var batch = NewBatch(action, comments);
                Run(batch, targets.Environment, Add(batch, chosen,
                    request => request.ApprovalTitle + " (" + request.Approver.Name + (act || request.IsCustom ? ": " + answers[request] : string.Empty) + ")", request => answers[request]));
            }
        }

        private string AdminName => adminAccess?.FullName ?? ConnectionDetail?.UserName ?? "an administrator";

        /// <summary>
        /// Emails each chosen approver a reminder from the admin's mailbox. The window starts on the saved default subject and
        /// message (templates with placeholders); if they are changed, asks whether to keep the new wording as the default,
        /// saved in the tool's XrmToolBox settings.
        /// </summary>
        private void Remind(IEnumerable<RespondDialog.Item> items, IReadOnlyList<string> skipped, IReadOnlyList<string> notes, ActionTargets targets)
        {
            var link = ReminderService.ReceivedApprovalsLink(targets.Environment.EnvironmentId);
            var sender = AdminName;
            var (savedSubject, savedMessage) = (settings.ReminderSubject ?? ReminderService.DefaultSubject, (settings.ReminderMessage ?? ReminderService.DefaultMessage).Replace("\r\n", "\n"));
            string Fill(PendingRequest request, string template, bool html) => ReminderService.Fill(template, request.Approver.Name, request.ApprovalTitle, sender, link, html);
            var list = items.ToList();
            using (var dialog = new ReminderDialog("Remind about " + Quantity(list.Select(item => ((PendingRequest)item.Value).ApprovalTitle).Distinct().ToList()), savedSubject, savedMessage,
                ReminderService.DefaultSubject, ReminderService.DefaultMessage, ReminderService.Placeholders, list, skipped, notes, (value, template) => Fill((PendingRequest)value, template, false)))
            {
                if (dialog.ShowDialog(this) != DialogResult.OK) return;
                var (subject, message) = (dialog.Subject.Trim(), dialog.Message.Trim());
                if ((subject != savedSubject.Trim() || message != savedMessage.Trim()) && MessageBox.Show(this, "You changed the reminder's wording. Make it your default for future reminders?",
                    "Remind", MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes)
                {
                    settings.ReminderSubject = subject == ReminderService.DefaultSubject ? null : subject;
                    settings.ReminderMessage = message == ReminderService.DefaultMessage ? null : message;
                    SaveSettings();
                }

                var batch = NewBatch(ApprovalAction.Remind, null);
                (batch.Subject, batch.Message, batch.Sender) = (subject, message, sender);
                Run(batch, targets.Environment, Add(batch, dialog.Selected<PendingRequest>(), request => request.ApprovalTitle + " (" + request.Approver.Name + ")"));
            }
        }

        private void ChooseAndCancel(List<Guid> ids, ActionTargets targets)
        {
            var approvals = targets.Approvals;
            if (approvals.Count == 0)
            {
                Tell("None of the chosen approvals is still open, so there is nothing to cancel.", "Cancel approval");
                return;
            }

            using (var dialog = new RespondDialog("Cancel " + Quantity(approvals.Select(approval => approval.Title).ToList()), "Cancel approval",
                "Cancels for every approver and cannot be undone. Your comment is attached to the approval as admin_comment.txt.",
                "Approvals to cancel", approvals.Select(approval => new RespondDialog.Item(approval, approval.Title, true)), Skipped(ids, approvals.Select(a => a.ApprovalId), " (already finished)")))
            {
                if (dialog.ShowDialog(this) != DialogResult.OK) return;
                var batch = NewBatch(ApprovalAction.Cancel, dialog.Comments);
                Run(batch, targets.Environment, Add(batch, dialog.Selected<OpenApproval>(), approval => approval.Title));
            }
        }

        /// <summary>
        /// A delegated token for the Teams Approvals API (or <paramref name="resource"/>, e.g. Microsoft Graph) in the tenant,
        /// as the person using the tool: the saved sign-in if it still works, otherwise the sign-in window. Signs in as
        /// Microsoft's Teams client unless a client ID is saved; one is asked for (with Entra's error) only if Entra refuses
        /// the client. Null if cancelled or refused for another reason (shown to the user).
        /// </summary>
        private async Task<AuthenticationResult> GetTeamsApprovalsTokenAsync(Guid tenant, string caption, string resource = null)
        {
            string error = null;
            while (true)
            {
                if (error != null)
                {
                    using (var dialog = new ClientIdDialog(settings.TeamsApprovalsClientId, error))
                    {
                        if (dialog.ShowDialog(this) != DialogResult.OK) return null;
                        if (dialog.ClientId != settings.TeamsApprovalsClientId) settings.TeamsApprovalsTokenCache = null; // a sign-in for another app registration is no use
                        settings.TeamsApprovalsClientId = dialog.ClientId;
                        SaveSettings();
                    }
                }

                try
                {
                    return await Auth(tenant).GetTokenAsync(ConnectionDetail?.UserName, ParentForm?.Handle ?? Handle, resource);
                }
                catch (MsalClientException ex) when (ex.ErrorCode == MsalError.AuthenticationCanceledError)
                {
                    return null;
                }
                catch (MsalServiceException ex) when (IsAppRegistrationError(ex))
                {
                    error = (string.IsNullOrEmpty(settings.TeamsApprovalsClientId) ? "Entra ID would not let Microsoft's Teams sign-in get this token, so this needs your own app registration:\n"
                        : "Entra ID rejected the app registration:\n") + ex.Message.Split('\r', '\n')[0];
                }
                catch (Exception ex)
                {
                    MessageBox.Show("Entra ID would not give you a token for " + (resource ?? "the Teams Approvals API (" + TeamsApprovalsAuth.ApiBaseUrl + ")") + ":\n\n" + ex.Message +
                        "\n\nThe app registration needs a delegated permission on the Approvals API (with admin consent if required). " +
                        "If the Approvals API offers none in your tenant, only Microsoft's own apps can call it.", caption, MessageBoxButtons.OK, MessageBoxIcon.Error);
                    return null;
                }
            }
        }

        /// <summary>
        /// Entra errors that mean the app registration is wrong, so asking again may help: app not found (AADSTS700016),
        /// redirect URI (50011), public client flows (7000218), tenant (90002), client not pre-authorised (65002),
        /// permission not on the app (650057), Conditional Access (53003), no reply address (500113).
        /// </summary>
        private static bool IsAppRegistrationError(MsalServiceException ex) => ex.ErrorCode == "unauthorized_client" || ex.ErrorCode == "invalid_client"
            || new[] { "AADSTS700016", "AADSTS50011", "AADSTS7000218", "AADSTS90002", "AADSTS65002", "AADSTS650057", "AADSTS53003", "AADSTS500113" }.Any(ex.Message.Contains);

        // ---------------------------------------------------------------- running a batch: check all, then do, journalled

        private ActionBatch NewBatch(ApprovalAction action, string comments) => new ActionBatch { Action = action, Comments = comments, OrganizationUrl = ConnectionDetail?.WebApplicationUrl };

        /// <summary>Adds an item to the batch for each target (an approver's request, or the approval for Cancel); the targets, in the same order.</summary>
        private static List<object> Add<T>(ActionBatch batch, IEnumerable<T> targets, Func<T, string> describe, Func<T, string> response = null)
        {
            var list = new List<object>();
            foreach (var target in targets)
            {
                object value = target;
                batch.Items.Add(new BatchItem
                {
                    ApprovalId = value is OpenApproval approval ? approval.ApprovalId : ((PendingRequest)value).ApprovalId,
                    RequestId = (value as PendingRequest)?.RequestId ?? Guid.Empty,
                    Title = describe(target),
                    Response = response?.Invoke(target),
                });
                list.Add(value);
            }

            return list;
        }

        /// <summary>The batch's window title and the words for doing it ("Approving") and having done it ("approved").</summary>
        internal static (string Caption, string Doing, string Done) Words(ActionBatch batch)
        {
            switch (batch.Action)
            {
                case ApprovalAction.Reassign: return ("Reassign", "Reassigning", "reassigned to " + batch.NewApproverName);
                case ApprovalAction.Cancel: return ("Cancel approval", "Cancelling", "cancelled");
                case ApprovalAction.Remind: return ("Remind", "Reminding", "reminded");
            }

            var approve = batch.Action == ApprovalAction.Approve;
            var custom = batch.Action == ApprovalAction.Respond || batch.Items.Any(item => item.Response != null && item.Response != batch.Action.ToString());
            return (batch.Action == ApprovalAction.Respond ? "Action" : batch.Action.ToString(), custom ? "Responding" : approve ? "Approving" : "Rejecting", custom ? "answered" : approve ? "approved" : "rejected");
        }

        /// <summary>Why the target cannot be acted on now, or null. Changes nothing.</summary>
        private static string Check(ApprovalActionService actions, ActionBatch batch, BatchItem item, object target, UserOption signedInUser)
        {
            if (target is OpenApproval approval) return actions.Precheck(approval);
            var request = (PendingRequest)target;
            if (batch.Action != ApprovalAction.Remind)
                return actions.Precheck(request, signedInUser, item.Response, batch.Action == ApprovalAction.Reassign ? NewApprover(batch) : null);
            if (request.Approver.Id == signedInUser.Id) return "That approver is you, so there is no one to remind.";
            if (!actions.GetEntraObjectIds(new[] { request.Approver.Id }).ContainsKey(request.Approver.Id)) return (request.Approver.Name ?? "The approver") + " has no Microsoft Entra ID account, so cannot be emailed.";
            return actions.Precheck(request, signedInUser);
        }

        /// <summary>Acts on the target as the signed-in user; returns a warning or null, throws if it was not done.</summary>
        private static string Act(ApprovalActionService actions, ActionBatch batch, BatchItem item, object target, UserOption signedInUser, string token, EnvironmentInfo environment)
        {
            switch (batch.Action)
            {
                case ApprovalAction.Cancel: return actions.Cancel((OpenApproval)target, signedInUser, batch.Comments, environment, token);
                case ApprovalAction.Reassign: return actions.Reassign((PendingRequest)target, NewApprover(batch), signedInUser, batch.Comments, environment, token);
                case ApprovalAction.Remind:
                    var request = (PendingRequest)target;
                    if (!actions.GetEntraObjectIds(new[] { request.Approver.Id }).TryGetValue(request.Approver.Id, out var approver))
                        throw new InvalidOperationException((request.Approver.Name ?? "The approver") + " has no Microsoft Entra ID account, so cannot be emailed.");
                    var link = ReminderService.ReceivedApprovalsLink(environment.EnvironmentId);
                    string Fill(string template, bool html) => ReminderService.Fill(template, request.Approver.Name, request.ApprovalTitle, batch.Sender, link, html);
                    new ReminderService(token).Send(approver, Fill(batch.Subject, false), Fill(batch.Message, true));
                    return null;
                default: return actions.Respond((PendingRequest)target, item.Response, signedInUser, batch.Comments, environment, token);
            }
        }

        private static UserOption NewApprover(ActionBatch batch) => new UserOption { Id = batch.NewApproverId, Name = batch.NewApproverName, Email = batch.NewApproverEmail };

        /// <summary>
        /// Signs in, then checks every target without changing anything. If any cannot be done, nothing has been done yet:
        /// the reasons are shown, with the choice to go ahead with the others. Then does them (see <see cref="Execute"/>).
        /// <paramref name="refused"/>: ones already found unable to be done, shown with the others.
        /// </summary>
        private async void Run(ActionBatch batch, EnvironmentInfo environment, List<object> targets, List<string> refused = null)
        {
            settings = settings ?? new Settings();
            var (caption, _, done) = Words(batch);
            if (targets.Count == 0)
            {
                if (refused?.Count > 0) GoAheadWithRest(caption, done, refused, 0);
                return;
            }

            var signIn = await GetTeamsApprovalsTokenAsync(environment.TenantId, caption, batch.Action == ApprovalAction.Remind ? ReminderService.GraphResource : null);
            if (signIn == null) return;
            WorkAsync(new WorkAsyncInfo
            {
                Message = "Checking the approvals...",
                Work = (worker, args) =>
                {
                    var actions = new ApprovalActionService(Service);
                    var signedInUser = actions.FindUser(signIn.Account.Username) ?? throw new InvalidOperationException(
                        "You signed in to Teams Approvals as " + signIn.Account.Username + ", but no user in this environment has that sign-in name or email.");
                    var problems = new string[targets.Count];
                    for (var i = 0; i < targets.Count; i++)
                    {
                        worker.ReportProgress(100 * i / targets.Count, "Checking " + (i + 1) + " of " + targets.Count + ": " + batch.Items[i].Title);
                        problems[i] = Check(actions, batch, batch.Items[i], targets[i], signedInUser);
                    }

                    args.Result = Tuple.Create(signedInUser, problems);
                },
                ProgressChanged = args => SetWorkingMessage(args.UserState as string),
                PostWorkCallBack = args =>
                {
                    if (args.Error != null)
                    {
                        ShowErrorDialog(args.Error, caption);
                        return;
                    }

                    var (signedInUser, problems) = (Tuple<UserOption, string[]>)args.Result;
                    var cannot = (refused ?? new List<string>()).Concat(problems.Select((problem, i) => problem == null ? null : batch.Items[i].Title + ": " + problem).Where(line => line != null)).ToList();
                    var go = Enumerable.Range(0, targets.Count).Where(i => problems[i] == null).ToList();
                    if (cannot.Count > 0 && !GoAheadWithRest(caption, done, cannot, go.Count))
                    {
                        ExecuteMethod(LoadApprovals); // the grid is behind what the check found
                        return;
                    }

                    batch.Items = go.Select(i => batch.Items[i]).ToList();
                    Execute(batch, environment, go.Select(i => targets[i]).ToList(), signIn, signedInUser);
                },
            });
        }

        /// <summary>Shows why some cannot be done (nothing has been yet) and asks whether to do the others. False if not, or none can.</summary>
        private bool GoAheadWithRest(string caption, string done, List<string> cannot, int can)
        {
            var text = Refusal(done, cannot, can);
            if (can == 0)
            {
                MessageBox.Show(text, caption, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return false;
            }

            return MessageBox.Show(text, caption, MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) == DialogResult.Yes;
        }

        internal static string Refusal(string done, List<string> cannot, int can) => "Nothing has been " + done + " yet. "
            + (can == 0 ? (cannot.Count == 1 ? "It can't be:" : "None of them can be:") : cannot.Count + " of " + (cannot.Count + can) + " can't be:")
            + "\n\n" + string.Join("\n\n", cannot)
            + (can == 0 ? string.Empty : "\n\nGo ahead with the other " + (can == 1 ? "one" : can.ToString()) + "?");

        /// <summary>Changes the batch journal (<see cref="Settings.Batches"/>) and saves it at once.</summary>
        private void Record(Action change)
        {
            lock (settingsLock)
            {
                change();
                SettingsManager.Instance.Save(GetType(), settings);
            }
        }

        /// <summary>
        /// Does the batch as the signed-in user. It is written to the journal first and each item as it starts and ends,
        /// so one cut short can be finished later (see <see cref="OfferUnfinished"/>); each is also written to the
        /// XrmToolBox log. Shows a summary ("3 of 4 approved"), offers to try the failed ones again (checked again first)
        /// and reloads.
        /// </summary>
        private void Execute(ActionBatch batch, EnvironmentInfo environment, List<object> targets, AuthenticationResult signIn, UserOption signedInUser)
        {
            var (caption, doing, done) = Words(batch);
            var borrowed = new SettingsJournal(this, batch.OrganizationUrl);
            batch.StartedOn = DateTime.UtcNow;
            Record(() => settings.Batches.Add(batch));
            WorkAsync(new WorkAsyncInfo
            {
                Message = doing + "...",
                Work = (worker, args) =>
                {
                    var actions = new ApprovalActionService(Service) { Journal = borrowed };
                    for (var i = 0; i < targets.Count; i++)
                    {
                        var item = batch.Items[i];
                        worker.ReportProgress(100 * i / targets.Count, doing + " " + (i + 1) + " of " + targets.Count + ": " + item.Title);
                        Record(() => item.State = BatchItemState.Started);
                        try
                        {
                            var warning = Act(actions, batch, item, targets[i], signedInUser, signIn.AccessToken, environment);
                            Record(() => { item.State = BatchItemState.Done; item.Result = warning; });
                        }
                        catch (Exception ex)
                        {
                            Record(() => { item.State = BatchItemState.Failed; item.Result = ex.Message; });
                        }

                        LogInfo("{0}: {1}: {2}{3}", caption, item.Title, item.State == BatchItemState.Done ? done : "not " + done, item.Result == null ? string.Empty : " (" + item.Result + ")");
                    }

                    Record(() => settings.Batches.Remove(batch));
                },
                ProgressChanged = args => SetWorkingMessage(args.UserState as string),
                PostWorkCallBack = args =>
                {
                    if (args.Error != null)
                    {
                        ShowErrorDialog(args.Error, caption); // the journal keeps the batch: offered again when the tool next connects
                        return;
                    }

                    var failed = Enumerable.Range(0, targets.Count).Where(i => batch.Items[i].State == BatchItemState.Failed).ToList();
                    var warnings = batch.Items.Where(item => item.State == BatchItemState.Done && item.Result != null).Select(item => item.Title + ": " + item.Result).ToList();
                    var text = (targets.Count - failed.Count) + " of " + targets.Count + " " + done + "."
                        + (failed.Count > 0 ? "\n\nNot " + done + ":\n" + string.Join("\n\n", failed.Select(i => batch.Items[i].Title + ": " + batch.Items[i].Result)) : string.Empty)
                        + (warnings.Count > 0 ? "\n\nWarnings:\n" + string.Join("\n\n", warnings) : string.Empty);
                    var icon = failed.Count == 0 && warnings.Count == 0 ? MessageBoxIcon.Information : MessageBoxIcon.Warning;
                    if (failed.Count == 0) MessageBox.Show(text, caption, MessageBoxButtons.OK, icon);
                    else if (MessageBox.Show(text + "\n\nTry the " + (failed.Count == 1 ? "one" : failed.Count.ToString()) + " not " + done + " again? " + (failed.Count == 1 ? "It is" : "Each is") + " checked again first.",
                        caption, MessageBoxButtons.YesNo, icon) == DialogResult.Yes)
                    {
                        Run(Retry(batch, failed.Select(i => batch.Items[i])), environment, failed.Select(i => targets[i]).ToList());
                        return; // it reloads when done
                    }

                    ExecuteMethod(LoadApprovals);
                },
            });
        }

        /// <summary>A fresh batch doing the same action to the given items again.</summary>
        internal static ActionBatch Retry(ActionBatch batch, IEnumerable<BatchItem> items) => new ActionBatch
        {
            OrganizationUrl = batch.OrganizationUrl,
            Action = batch.Action,
            Comments = batch.Comments,
            NewApproverId = batch.NewApproverId,
            NewApproverName = batch.NewApproverName,
            NewApproverEmail = batch.NewApproverEmail,
            Subject = batch.Subject,
            Message = batch.Message,
            Sender = batch.Sender,
            Items = items.Select(item => new BatchItem { ApprovalId = item.ApprovalId, RequestId = item.RequestId, Title = item.Title, Response = item.Response }).ToList(),
        };

        /// <summary>
        /// A batch an earlier action never finished in this environment (XrmToolBox closed in the middle): shows what was
        /// done and offers to try the rest again, each checked first. Once per connection, after the approvals load.
        /// </summary>
        private void OfferUnfinished()
        {
            if (unfinishedOffered || settings?.Batches == null || Service == null) return;
            unfinishedOffered = true;
            ActionBatch batch;
            lock (settingsLock) batch = settings.Batches.FirstOrDefault(saved => string.Equals(saved.OrganizationUrl, ConnectionDetail?.WebApplicationUrl, StringComparison.OrdinalIgnoreCase));
            if (batch == null) return;

            var rest = Unfinished(batch);
            var answer = MessageBox.Show(UnfinishedText(batch, rest.Count), Words(batch).Caption, rest.Count == 0 ? MessageBoxButtons.OK : MessageBoxButtons.YesNoCancel, MessageBoxIcon.Question);
            if (answer == DialogResult.Cancel) return; // asked again next time
            Record(() => settings.Batches.Remove(batch));
            if (answer == DialogResult.Yes) ExecuteMethod(RetryUnfinished, Retry(batch, rest));
        }

        /// <summary>The items of a batch cut short still to do: not done, and (for a reminder) not perhaps sent already.</summary>
        internal static List<BatchItem> Unfinished(ActionBatch batch) =>
            batch.Items.Where(item => item.State != BatchItemState.Done && !(item.State == BatchItemState.Started && batch.Action == ApprovalAction.Remind)).ToList();

        internal static string UnfinishedText(ActionBatch batch, int rest)
        {
            var (caption, _, done) = Words(batch);
            string Line(BatchItem item)
            {
                switch (item.State)
                {
                    case BatchItemState.Done: return "✓ " + item.Title + ": " + done;
                    case BatchItemState.Failed: return "✗ " + item.Title + ": failed (" + item.Result + ")";
                    case BatchItemState.Started: return "? " + item.Title + ": under way when it stopped" + (batch.Action == ApprovalAction.Remind ? ", so it may have been sent and is not sent again" : ", so it may have gone through");
                    default: return "• " + item.Title + ": not started";
                }
            }

            return "An action did not finish (XrmToolBox may have closed in the middle): " + caption + " on " + batch.Items.Count + (batch.Items.Count == 1 ? " approval" : " approvals")
                + ", started " + batch.StartedOn.ToLocalTime().ToString("g") + ".\n\n" + string.Join("\n", batch.Items.Take(15).Select(Line))
                + (batch.Items.Count > 15 ? "\n• and " + (batch.Items.Count - 15) + " more" : string.Empty)
                + (rest == 0 ? "\n\nThere is nothing left in it to try again."
                    : "\n\nTry the " + (rest == 1 ? "one" : rest.ToString()) + " not done again? Each is checked first, so one that went through after all is not done twice.\n\nNo forgets it; Cancel asks again next time.");
        }

        /// <summary>Looks up what a batch cut short still applies to and runs it (named so XrmToolBox can run it after connecting).</summary>
        private void RetryUnfinished(ActionBatch batch)
        {
            var cancel = batch.Action == ApprovalAction.Cancel;
            Guid Key(BatchItem item) => cancel ? item.ApprovalId : item.RequestId;
            WorkAsync(new WorkAsyncInfo
            {
                Message = "Finding the approvals...",
                Work = (worker, args) =>
                {
                    var actions = new ApprovalActionService(Service);
                    var ids = batch.Items.Select(item => item.ApprovalId).Distinct().ToList();
                    args.Result = Tuple.Create(actions.GetEnvironment(), cancel
                        ? actions.GetOpenApprovals(ids).ToDictionary(approval => approval.ApprovalId, approval => (object)approval)
                        : actions.GetPendingRequests(ids).ToDictionary(request => request.RequestId, request => (object)request));
                },
                PostWorkCallBack = args =>
                {
                    if (args.Error != null)
                    {
                        ShowErrorDialog(args.Error, Words(batch).Caption);
                        return;
                    }

                    var (environment, found) = (Tuple<EnvironmentInfo, Dictionary<Guid, object>>)args.Result;
                    var gone = batch.Items.Where(item => !found.ContainsKey(Key(item))).ToList();
                    batch.Items.RemoveAll(gone.Contains);
                    var targets = batch.Items.Select(item => found[Key(item)]).ToList();
                    targets.OfType<PendingRequest>().ToList().ForEach(request => request.ApprovalTitle = GridTitle(request.ApprovalId));
                    Run(batch, environment, targets, gone.Select(item => item.Title + ": " + (cancel ? "it has already finished." : "it is no longer waiting on that approver (done, or answered or reassigned by someone else).")).ToList());
                },
            });
        }

        // ---------------------------------------------------------------- toolbar and search

        private void tsbModifyQuery_CheckedChanged(object sender, EventArgs e) => queryEditor.Visible = splitterQuery.Visible = tsbModifyQuery.Checked;

        /// <summary>Run in the query panel: clears the grid's filters and search (the query has them) and reloads with it.</summary>
        private void QueryEditor_RunRequested(object sender, string filterXml)
        {
            searchDelay.Stop();
            tstSearch.TextChanged -= tstSearch_TextChanged;
            tstSearch.Clear();
            tstSearch.TextChanged += tstSearch_TextChanged;
            dataGridControl1.ClearFilters();
            activeFilterXml = filterXml;
            ExecuteMethod(LoadApprovals);
        }

        /// <summary>Searches as you type, after a short pause so large lists stay responsive.</summary>
        private void tstSearch_TextChanged(object sender, EventArgs e)
        {
            searchDelay.Stop();
            searchDelay.Start();
        }

        private void searchDelay_Tick(object sender, EventArgs e)
        {
            searchDelay.Stop();
            dataGridControl1.SetSearchText(tstSearch.Text);
        }

        /// <summary>Escape clears the search; Enter searches straight away.</summary>
        private void tstSearch_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.KeyCode == Keys.Escape) tstSearch.Clear();
            else if (e.KeyCode == Keys.Enter) searchDelay_Tick(sender, e);
            else return;
            e.SuppressKeyPress = true;
        }

        private void tslSearchIcon_Click(object sender, EventArgs e) => tstSearch.Focus();

        /// <summary>Stretches the search box across the toolbar.</summary>
        private void toolStripSearch_Resize(object sender, EventArgs e) =>
            tstSearch.Width = Math.Max(150, toolStripSearch.ClientSize.Width - tslSearchIcon.Width - toolStripSearch.Padding.Horizontal - 16);

        private void ApprovalAdminControl_Load(object sender, EventArgs e)
        {
            if (!SettingsManager.Instance.TryLoad(GetType(), out settings))
            {
                settings = new Settings();
                LogWarning("Settings not found => a new settings file has been created!");
            }

            settings.BorrowedRows = settings.BorrowedRows ?? new List<BorrowedRow>();
            settings.Batches = settings.Batches ?? new List<ActionBatch>();
            ExecuteMethod(LoadApprovals); // asks for a connection first when there is none
        }

        /// <summary>Loads the approvals (and, once per connection, the admin check) off the UI thread into the grid.</summary>
        private void LoadApprovals()
        {
            WorkAsync(new WorkAsyncInfo
            {
                Message = "Loading approvals...",
                Work = (worker, args) =>
                {
                    if (adminAccess == null)
                    {
                        try
                        {
                            (adminAccess, accessProblem) = (new ApprovalActionService(Service).GetAdminAccess(), null);
                        }
                        catch (Exception ex)
                        {
                            accessProblem = ex.Message;
                        }
                    }

                    args.Result = new ApprovalService(Service).GetApprovals(activeFilterXml);
                },
                PostWorkCallBack = args =>
                {
                    if (args.Error != null)
                    {
                        ShowErrorDialog(args.Error, "Error loading approvals");
                        return;
                    }

                    var result = (ApprovalLoadResult)args.Result;
                    dataGridControl1.ShowApprovals(result.Approvals);
                    queryEditor.SetQueryParts(result.FetchXmlPrefix, result.FetchXmlSuffix);
                    queryEditor.SetTableColumns(result.TableColumns);
                    UpdateActionButtons();
                    if (result.Approvals.Rows.Count == 0) Tell("No approvals match the query.", "Approvals");
                    if (adminAccess?.IsSystemAdministrator == true && !OfferLeftovers()) OfferUnfinished(); // rows first: a batch cut short may have left some
                }
            });
        }

        private void tsbRefresh_Click(object sender, EventArgs e) => ExecuteMethod(LoadApprovals);

        /// <summary>Swaps the grid headers between friendly and logical names; the button shows what the next press does.</summary>
        private void tsbHeaderNames_Click(object sender, EventArgs e)
        {
            dataGridControl1.UseLogicalNameHeaders(showLogicalNames = !showLogicalNames);
            tsbHeaderNames.Text = showLogicalNames ? "Show friendly names" : "Show logical names";
        }

        private void buttonResetSettings_Click(object sender, EventArgs e)
        {
            settings = new Settings();
            SaveSettings();
            MessageBox.Show("Settings have been reset to default.", "Settings Reset", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }

        private void ApprovalAdminControl_OnCloseTool(object sender, EventArgs e)
        {
            if (settings != null) SaveSettings();
        }

        public override void UpdateConnection(IOrganizationService newService, ConnectionDetail detail, string actionName, object parameter)
        {
            base.UpdateConnection(newService, detail, actionName, parameter);
            (profilePhotos, tenantId, adminAccess, accessProblem, leftoversOffered, unfinishedOffered) = (new ProfilePhotos(), null, null, null, false, false);
            if (settings == null || detail == null) return; // settings is null until Load, which loads the approvals itself
            settings.LastUsedOrganizationWebappUrl = detail.WebApplicationUrl;
            LogInfo("Connection has changed to: {0}", detail.WebApplicationUrl);

            // Switched while open (no action waiting on the connection): the rows shown belong to the old environment, so
            // drop them before anything can be ticked or acted on, and load the new environment's.
            if (!string.IsNullOrEmpty(actionName)) return;
            dataGridControl1.Clear();
            UpdateActionButtons();
            ExecuteMethod(LoadApprovals);
        }
    }
}
