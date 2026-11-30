using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading;
using ApprovalAdministrationTool.Models;
using Microsoft.Crm.Sdk.Messages;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Metadata;
using Microsoft.Xrm.Sdk.Query;
using static ApprovalAdministrationTool.Services.Xrm;

namespace ApprovalAdministrationTool.Services
{
    /// <summary>What the action panel can do to an approval. Respond is the Action button shown for custom responses.</summary>
    public enum ApprovalAction { Approve, Reject, Reassign, Cancel, Remind, Respond }

    /// <summary>An approver's active approval request: the one row that is answered or handed to someone else.</summary>
    internal sealed class PendingRequest
    {
        public Guid RequestId { get; set; }
        public Guid ApprovalId { get; set; }
        public string ApprovalTitle { get; set; }
        public EntityReference Approver { get; set; }

        /// <summary>The answers the approver can give, as stored: a JSON list such as ["Approve","Reject"].</summary>
        public string Options { get; set; }

        /// <summary>Others in this approval's open steps (user ID → 1-based step): Teams will not reassign to them.</summary>
        public IDictionary<Guid, int> OthersInSteps { get; set; } = new Dictionary<Guid, int>();

        /// <summary>Whether the approval has more than one step.</summary>
        public bool Sequential { get; set; }

        /// <summary>Whether the approval waits for everyone (answered requests stay active).</summary>
        public bool WaitsForAll { get; set; }

        /// <summary>For an approval that waits for everyone: who has responded (and how) and who has not.</summary>
        public string ResponseSummary { get; set; }

        /// <summary>Why this request cannot be reassigned to the user, or null if it can.</summary>
        public string WhyNotReassignTo(Guid userId) => Approver != null && Approver.Id == userId ? "already the approver"
            : OthersInSteps.TryGetValue(userId, out var step) ? (Sequential ? "already on step " + step : "already an approver") : null;

        public bool Accepts(string response) => string.IsNullOrEmpty(Options) || Choices.Any(choice => Same(choice, response));

        /// <summary>The answers the approver can give (Approve and Reject when not stored).</summary>
        public IReadOnlyList<string> Choices => ParseChoices(Options);

        /// <summary>Whether the approval has custom responses (anything but exactly Approve and Reject).</summary>
        public bool IsCustom => !(Choices.Count == 2 && Choices.Any(c => Same(c, "Approve")) && Choices.Any(c => Same(c, "Reject")));

        private static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

        internal static IReadOnlyList<string> ParseChoices(string options)
        {
            try
            {
                using (var stream = new System.IO.MemoryStream(Encoding.UTF8.GetBytes(options)))
                {
                    var choices = ((string[])new System.Runtime.Serialization.Json.DataContractJsonSerializer(typeof(string[])).ReadObject(stream))
                        .Where(choice => !string.IsNullOrWhiteSpace(choice)).ToList();
                    if (choices.Count > 0) return choices;
                }
            }
            catch (Exception)
            {
                // Missing or not a JSON list: a basic approval.
            }

            return new[] { "Approve", "Reject" };
        }
    }

    /// <summary>An approval that is still open, so it can be cancelled.</summary>
    internal sealed class OpenApproval
    {
        public Guid ApprovalId { get; set; }
        public string Title { get; set; }
        public EntityReference Owner { get; set; }
    }

    /// <summary>A Dataverse user the approval can be reassigned to.</summary>
    internal sealed class UserOption
    {
        public Guid Id { get; set; }
        public string Name { get; set; }
        public string Email { get; set; }
        public override string ToString() => string.IsNullOrEmpty(Email) ? Name : Name + "  <" + Email + ">";
    }

    /// <summary>Who is using the tool, and whether they hold System Administrator (directly or through a team).</summary>
    internal sealed class AdminAccess
    {
        public Guid UserId { get; set; }
        public string FullName { get; set; }
        public bool IsSystemAdministrator { get; set; }
    }

    /// <summary>
    /// A record of rows assigned to the admin for an action, so they can be given back if the action never finishes.
    /// Called off the UI thread.
    /// </summary>
    internal interface IBorrowJournal
    {
        void Borrowed(EntityReference row, EntityReference owner, UserOption borrower, string title);
        void Returned(EntityReference row);
    }

    /// <summary>The Power Platform environment and tenant of the Dataverse connection.</summary>
    internal sealed class EnvironmentInfo
    {
        public string EnvironmentId { get; set; }
        public Guid TenantId { get; set; }
    }

    /// <summary>
    /// Approves, rejects, reassigns and cancels approvals through the undocumented Teams Approvals API (see
    /// https://www.matthewdevaney.com/reassign-an-approval-in-power-automate/ and
    /// https://www.matthewdevaney.com/cancel-an-approval-in-power-automate/), as the person using the tool. The API only
    /// lets people act on rows they own, so the row is assigned to them first and given back afterwards; the approval
    /// record always ends up with its original owner. If the API call fails, the Dataverse changes are undone.
    /// No UI code: call from inside WorkAsync.
    /// </summary>
    internal sealed class ApprovalActionService
    {
        private const string RequestEntity = "msdyn_flow_approvalrequest";
        private const string RequestApprovalLookup = "msdyn_flow_approvalrequest_approval";
        private const string RequestOptions = "msdyn_flow_approvalrequest_options";
        private const string ResponseEntity = "msdyn_flow_approvalresponse";
        private const string ResponseApprovalLookup = "msdyn_flow_approvalresponse_approval";
        private const string ResponseStep = "msdyn_flow_approvalresponse_stepnumber";
        private const string ResponseValue = "msdyn_flow_approvalresponse_response";
        private const string ApprovalTitle = "msdyn_flow_approval_title";
        private const string AllowReassign = "msdyn_flow_approval_allowreassign";
        private const string AllowCancel = "msdyn_flow_approval_allowcancel";

        private static readonly HttpClient Http = new HttpClient { BaseAddress = new Uri(TeamsApprovalsAuth.ApiBaseUrl) };
        private static int waitSeconds = 20; // how long a response or cancellation may take to appear in Dataverse

        /// <summary>The role every System Administrator role copy (one per business unit) is made from.</summary>
        public static readonly Guid SystemAdministratorRoleTemplate = new Guid("627090ff-40a3-4053-8790-584edc5be201");

        private readonly IOrganizationService service;
        private string requestAllowReassignColumn;
        private bool requestAllowReassignLooked;

        public ApprovalActionService(IOrganizationService service) => this.service = service ?? throw new ArgumentNullException(nameof(service));

        /// <summary>Records rows assigned to the admin for an action until they are given back; optional.</summary>
        public IBorrowJournal Journal { get; set; }

        public AdminAccess GetAdminAccess()
        {
            var userId = ((WhoAmIResponse)service.Execute(new WhoAmIRequest())).UserId;
            return new AdminAccess
            {
                UserId = userId,
                FullName = service.Retrieve("systemuser", userId, new ColumnSet("fullname")).Get<string>("fullname") ?? userId.ToString(),
                IsSystemAdministrator = HasRole(userId, false) || HasRole(userId, true),
            };
        }

        /// <summary>Whether the user has the System Administrator role, given directly or through a team.</summary>
        private bool HasRole(Guid userId, bool throughTeam)
        {
            var query = Query("role", new ColumnSet(false), ("roletemplateid", SystemAdministratorRoleTemplate));
            query.TopCount = 1;
            var link = throughTeam ? query.AddLink("teamroles", "roleid", "roleid").AddLink("teammembership", "teamid", "teamid") : query.AddLink("systemuserroles", "roleid", "roleid");
            link.LinkCriteria.AddCondition("systemuserid", ConditionOperator.Equal, userId);
            return service.RetrieveMultiple(query).Entities.Count > 0;
        }

        /// <summary>The Microsoft Entra ID object IDs of the given Dataverse users (those that have one).</summary>
        public Dictionary<Guid, Guid> GetEntraObjectIds(IEnumerable<Guid> userIds)
        {
            var ids = userIds.Distinct().Cast<object>().ToArray();
            return ids.Length == 0 ? new Dictionary<Guid, Guid>() : service.RetrieveMultiple(Query("systemuser", new ColumnSet("azureactivedirectoryobjectid"), ("systemuserid", ids))).Entities
                .Where(user => user.Get<Guid?>("azureactivedirectoryobjectid") is Guid id && id != Guid.Empty)
                .ToDictionary(user => user.Id, user => user.Get<Guid>("azureactivedirectoryobjectid"));
        }

        /// <summary>Gives a row left with the admin back to its owner, if the admin still owns it; says what happened.</summary>
        public string GiveBackLeftover(EntityReference row, EntityReference owner, Guid borrowerId)
        {
            EntityReference now;
            try
            {
                now = service.Retrieve(row.LogicalName, row.Id, new ColumnSet("ownerid")).Get<EntityReference>("ownerid");
            }
            catch (Exception ex)
            {
                return "could not be read (" + ex.Message + "); it may have been deleted";
            }

            if (now?.Id != borrowerId) return now?.Id == owner.Id ? "already back with " + (owner.Name ?? "its owner") : "now owned by someone else, left as it is";
            SetOwner(row, owner);
            return "given back to " + (owner.Name ?? owner.Id.ToString());
        }

        // ------------------------------------------------------------ lookups

        /// <summary>The environment ID (sent to the API as FlowEnvironment) and the tenant to sign in to.</summary>
        public EnvironmentInfo GetEnvironment()
        {
            var detail = ((RetrieveCurrentOrganizationResponse)service.Execute(new RetrieveCurrentOrganizationRequest())).Detail;
            return new EnvironmentInfo { EnvironmentId = detail.EnvironmentId, TenantId = Guid.Parse(detail.TenantId) };
        }

        /// <summary>
        /// The active requests (one per approver still to respond) of the given approvals that are still open, on each
        /// approval's current step.
        /// </summary>
        public List<PendingRequest> GetPendingRequests(IReadOnlyCollection<Guid> approvalIds)
        {
            var result = new List<PendingRequest>();
            if (approvalIds.Count == 0) return result;

            var query = Query(RequestEntity, new ColumnSet(RequestApprovalLookup, "ownerid", RequestOptions), ("statecode", 0), (RequestApprovalLookup, approvalIds.Cast<object>().ToArray()));
            ApprovalSteps.LinkOpenApproval(query, RequestApprovalLookup);
            query.LinkEntities.Last().Columns.AddColumn(ApprovalColumns.ModelType);
            var all = service.RetrieveMultiple(query).Entities;
            Guid ApprovalOf(Entity request) => request.Get<EntityReference>(RequestApprovalLookup)?.Id ?? Guid.Empty;
            int StepOf(Entity request) => request.Get<int?>(ApprovalSteps.RequestStep) ?? 0;

            // Approvals that wait for everyone keep answered requests active, so their responses tell who has answered.
            var waitForAll = new HashSet<Guid>(all.Where(request => ApprovalColumns.WaitForAllModelTypes.Contains(request.Aliased<string>("approval." + ApprovalColumns.ModelType) ?? string.Empty)).Select(ApprovalOf));
            var responses = GetResponses(waitForAll);
            var summaries = new Dictionary<Guid, List<string>>();
            foreach (var request in all)
            {
                var approval = request.Get<EntityReference>(RequestApprovalLookup);
                var owner = request.Owner();
                if (approval == null || owner == null || !ApprovalSteps.IsCurrent(request)) continue;
                if (waitForAll.Contains(approval.Id))
                {
                    var answered = responses.FirstOrDefault(r => r.ApprovalId == approval.Id && r.Step == StepOf(request) && r.OwnerId == owner.Id);
                    if (!summaries.TryGetValue(approval.Id, out var lines)) summaries[approval.Id] = lines = new List<string>();
                    lines.Add((owner.Name ?? owner.Id.ToString()) + (answered.OwnerId == Guid.Empty ? ": waiting" : ": responded " + (answered.Value ?? "(no value)")));
                    if (answered.OwnerId != Guid.Empty) continue; // answered already: nothing left to answer or reassign
                }

                result.Add(new PendingRequest
                {
                    RequestId = request.Id,
                    ApprovalId = approval.Id,
                    ApprovalTitle = approval.Name ?? (request.FormattedValues.TryGetValue(RequestApprovalLookup, out var title) ? title : approval.Id.ToString()),
                    Approver = owner,
                    Options = request.Get<string>(RequestOptions),
                    WaitsForAll = waitForAll.Contains(approval.Id),
                });
            }

            foreach (var pending in result)
            {
                if (pending.WaitsForAll) pending.ResponseSummary = summaries.TryGetValue(pending.ApprovalId, out var lines) ? string.Join("; ", lines) : null;

                // Who else the approval's steps are with (all steps' requests are active from the start).
                var siblings = all.Where(request => ApprovalOf(request) == pending.ApprovalId).ToList();
                pending.Sequential = siblings.Select(StepOf).Distinct().Count() > 1;
                foreach (var other in siblings.Where(request => request.Id != pending.RequestId))
                {
                    var owner = other.Get<EntityReference>("ownerid");
                    var step = StepOf(other) + 1;
                    if (owner != null && owner.Id != pending.Approver.Id && (!pending.OthersInSteps.TryGetValue(owner.Id, out var known) || step < known)) pending.OthersInSteps[owner.Id] = step;
                }
            }

            return result;
        }

        /// <summary>Who has responded to these approvals on which step, and what (a response counts for whoever gave it).</summary>
        private List<(Guid ApprovalId, int Step, Guid OwnerId, string Value)> GetResponses(ICollection<Guid> approvalIds)
        {
            if (approvalIds.Count == 0) return new List<(Guid, int, Guid, string)>();
            return service.RetrieveMultiple(Query(ResponseEntity, new ColumnSet(ResponseApprovalLookup, ResponseStep, ResponseValue, "ownerid"), (ResponseApprovalLookup, approvalIds.Cast<object>().ToArray()))).Entities
                .Where(r => r.Get<EntityReference>(ResponseApprovalLookup) != null && r.Get<EntityReference>("ownerid") != null)
                .Select(r => (r.Get<EntityReference>(ResponseApprovalLookup).Id, r.Get<int?>(ResponseStep) ?? 0, r.Get<EntityReference>("ownerid").Id, r.Get<string>(ResponseValue)))
                .ToList();
        }

        /// <summary>Those of the given approvals that are still open.</summary>
        public List<OpenApproval> GetOpenApprovals(IReadOnlyCollection<Guid> approvalIds)
        {
            if (approvalIds.Count == 0) return new List<OpenApproval>();
            return service.RetrieveMultiple(Query(ApprovalColumns.EntityName, new ColumnSet(ApprovalTitle, "ownerid"), ("statecode", 0), (ApprovalColumns.Id, approvalIds.Cast<object>().ToArray()))).Entities
                .Select(approval => new OpenApproval { ApprovalId = approval.Id, Title = approval.Get<string>(ApprovalTitle) ?? approval.Id.ToString(), Owner = approval.Get<EntityReference>("ownerid") })
                .ToList();
        }

        /// <summary>
        /// The people an approval can be reassigned to, by name: enabled users with an Entra ID account, an email and an
        /// interactive access mode (Read-Write, Administrative or Read). Application, SYSTEM, INTEGRATION, non-interactive,
        /// support and delegated admin users are left out.
        /// </summary>
        public List<UserOption> GetPeople()
        {
            var query = Query("systemuser", new ColumnSet("fullname", "internalemailaddress", "domainname"), ("isdisabled", false));
            query.Criteria.AddCondition("applicationid", ConditionOperator.Null);
            query.Criteria.AddCondition("azureactivedirectoryobjectid", ConditionOperator.NotNull);
            query.Criteria.AddCondition("internalemailaddress", ConditionOperator.NotNull);
            query.Criteria.AddCondition("accessmode", ConditionOperator.In, 0, 1, 2);
            query.AddOrder("fullname", OrderType.Ascending);
            return service.RetrieveAll(query).Select(ToUserOption).ToList();
        }

        /// <summary>The Dataverse user signed in to Teams Approvals (matched by sign-in name or email), or null.</summary>
        public UserOption FindUser(string userPrincipalName)
        {
            var query = new QueryExpression("systemuser") { ColumnSet = new ColumnSet("fullname", "internalemailaddress", "domainname"), TopCount = 1 };
            var match = query.Criteria.AddFilter(LogicalOperator.Or);
            match.AddCondition("domainname", ConditionOperator.Equal, userPrincipalName);
            match.AddCondition("internalemailaddress", ConditionOperator.Equal, userPrincipalName);
            var user = service.RetrieveMultiple(query).Entities.FirstOrDefault();
            return user == null ? null : ToUserOption(user);
        }

        private static UserOption ToUserOption(Entity user) => new UserOption
        {
            Id = user.Id,
            Name = user.Get<string>("fullname") ?? user.Id.ToString(),
            Email = string.IsNullOrEmpty(user.Get<string>("internalemailaddress")) ? user.Get<string>("domainname") : user.Get<string>("internalemailaddress"),
        };

        // ------------------------------------------------------------ actions

        /// <summary>
        /// Reassigns one request (of the current step) to <paramref name="newApprover"/>: refuses first if it is no longer
        /// waiting or the new approver is already in the steps; switches Allow Reassign on; assigns the request to the
        /// caller; calls /api/reassignApproval; gives the request back to the old approver and keeps the record's owner.
        /// If the call fails the changes are undone and the error thrown.
        /// </summary>
        /// <returns>Null, or a warning if it worked but giving back failed.</returns>
        public string Reassign(PendingRequest request, UserOption newApprover, UserOption caller, string comments, EnvironmentInfo environment, string accessToken)
        {
            var row = new EntityReference(RequestEntity, request.RequestId) { Name = request.ApprovalTitle };
            EntityReference recordOwner = null;
            Act(undo =>
            {
                var approval = service.Retrieve(ApprovalColumns.EntityName, request.ApprovalId, new ColumnSet(AllowReassign, "ownerid", ApprovalSteps.CurrentStep));
                CheckStillWaiting(request, approval);
                CheckNotInSteps(request, newApprover);
                recordOwner = approval.Get<EntityReference>("ownerid");
                SwitchOn(approval, AllowReassign, undo);
                var requestAllowReassign = RequestAllowReassignColumn();
                if (requestAllowReassign != null) SwitchOn(service.Retrieve(RequestEntity, request.RequestId, new ColumnSet(requestAllowReassign)), requestAllowReassign, undo);
                TakeOver(row, request.Approver, caller, undo);
                Send(HttpMethod.Post, "/api/reassignApproval", "{\"AssignedTo\":" + Json(newApprover.Email) + ",\"ApprovalId\":" + Json(request.ApprovalId.ToString())
                    + ",\"ApprovalRequestId\":" + Json(request.RequestId.ToString()) + ",\"Properties\":{\"Response\":\"\",\"Comments\":" + Json(comments ?? string.Empty)
                    + "},\"FlowEnvironment\":" + Json(environment.EnvironmentId) + "}", accessToken);
            });
            return Lines(GiveBack(row, request.Approver, caller, "the old request"), KeepRecordOwner(request.ApprovalId, recordOwner));
        }

        /// <summary>
        /// Answers one request with <paramref name="response"/>: assigns it to the caller, calls /api/UpdateApproval, waits
        /// for the response in Dataverse, then gives it back and keeps the record's owner. If the call fails it is undone.
        /// </summary>
        /// <returns>Null, or a warning if it was answered but the rest did not go as expected.</returns>
        public string Respond(PendingRequest request, string response, UserOption caller, string comments, EnvironmentInfo environment, string accessToken)
        {
            var row = new EntityReference(RequestEntity, request.RequestId) { Name = request.ApprovalTitle };
            CheckStillWaiting(request, service.Retrieve(ApprovalColumns.EntityName, request.ApprovalId, new ColumnSet(ApprovalSteps.CurrentStep)));

            CheckNotAlsoApprover(request, caller);
            var recordOwner = ApprovalOwner(request.ApprovalId);
            var responsesBefore = CountResponses(request.ApprovalId, caller);
            Act(undo =>
            {
                TakeOver(row, request.Approver, caller, undo);
                Send(HttpMethod.Post, "/api/UpdateApproval", "{\"ApprovalId\":" + Json(request.ApprovalId.ToString()) + ",\"Properties\":{\"Response\":" + Json(response)
                    + ",\"Comments\":" + Json(comments ?? string.Empty) + "},\"FlowEnvironment\":" + Json(environment.EnvironmentId) + "}", accessToken);
            });
            var recorded = WaitUntil(() => CountResponses(request.ApprovalId, caller) > responsesBefore);
            return Lines(recorded ? null : "Teams accepted it, but the response has not appeared in Dataverse yet. Refresh in a minute to check.",
                GiveBack(row, request.Approver, caller, "the request"), KeepRecordOwner(request.ApprovalId, recordOwner));
        }

        /// <summary>
        /// Cancels an approval for everyone: switches Allow Cancel on, assigns the approval to the caller (only its owner
        /// may cancel), calls DELETE /api/cancelApproval, waits for it to close, gives it back and attaches the comment as a
        /// text file (the API takes none). If the call fails it is undone.
        /// </summary>
        /// <returns>Null, or a warning if it was cancelled but the rest did not go as expected.</returns>
        public string Cancel(OpenApproval approval, UserOption caller, string comments, EnvironmentInfo environment, string accessToken)
        {
            var row = new EntityReference(ApprovalColumns.EntityName, approval.ApprovalId) { Name = approval.Title };
            Act(undo =>
            {
                SwitchOn(service.Retrieve(row.LogicalName, row.Id, new ColumnSet(AllowCancel)), AllowCancel, undo);
                TakeOver(row, approval.Owner, caller, undo);
                Send(HttpMethod.Delete, "/api/cancelApproval/" + approval.ApprovalId + "?flowEnvironment=" + Uri.EscapeDataString(environment.EnvironmentId), null, accessToken);
            });
            var closed = WaitUntil(() => service.Retrieve(row.LogicalName, row.Id, new ColumnSet("statecode")).Get<OptionSetValue>("statecode")?.Value == 1);
            return Lines(closed ? null : "Teams accepted it, but the approval is still open in Dataverse. Refresh in a minute to check.",
                GiveBack(row, approval.Owner, caller, "the approval"), AttachComment(row, comments));
        }

        // ------------------------------------------------------------ checks before a batch (they change nothing)

        /// <summary>
        /// Why <paramref name="caller"/> cannot act on the request now, or null: it must still be waiting on the same
        /// approver on the current step; a <paramref name="response"/> must be one it offers, from a caller who is not also
        /// waiting on it; a <paramref name="newApprover"/> must be neither the caller nor already in its steps.
        /// </summary>
        public string Precheck(PendingRequest request, UserOption caller, string response = null, UserOption newApprover = null) => Problem(() =>
        {
            CheckStillWaiting(request, service.Retrieve(ApprovalColumns.EntityName, request.ApprovalId, new ColumnSet(ApprovalSteps.CurrentStep)));
            if (response != null)
            {
                if (!request.Accepts(response)) throw new InvalidOperationException("\"" + response + "\" is not one of its responses (" + string.Join(", ", request.Choices) + ").");
                CheckNotAlsoApprover(request, caller);
            }

            if (newApprover == null) return;
            if (newApprover.Id == caller.Id) throw new InvalidOperationException("Teams won't reassign an approval to the person doing the reassigning. Pick someone else.");
            CheckNotInSteps(request, newApprover);
        });

        /// <summary>Why the approval cannot be cancelled now (it has finished), or null.</summary>
        public string Precheck(OpenApproval approval) => Problem(() =>
        {
            if (service.Retrieve(ApprovalColumns.EntityName, approval.ApprovalId, new ColumnSet("statecode")).Get<OptionSetValue>("statecode")?.Value != 0)
                throw new InvalidOperationException("It has already finished (answered or cancelled) in the meantime.");
        });

        /// <summary>The refusal a check throws, or null. Anything else (Dataverse unreachable, say) is thrown on.</summary>
        private static string Problem(Action check)
        {
            try
            {
                check();
                return null;
            }
            catch (InvalidOperationException ex)
            {
                return ex.Message;
            }
        }

        /// <summary>Attaches the comment as a text file (Teams shows a note without a file as "null.txt").</summary>
        private string AttachComment(EntityReference approval, string comments)
        {
            if (string.IsNullOrWhiteSpace(comments)) return null;
            return Try(() => service.Create(new Entity("annotation")
            {
                ["objectid"] = approval,
                ["subject"] = "Cancelled",
                ["notetext"] = comments,
                ["isdocument"] = true,
                ["filename"] = "admin_comment.txt",
                ["mimetype"] = "text/plain",
                ["documentbody"] = Convert.ToBase64String(Encoding.UTF8.GetBytes(comments)),
            }), "Done, but the comment could not be attached: ");
        }

        // ------------------------------------------------------------ borrowing rows and giving them back

        /// <summary>Runs the steps of an action; if one fails, undoes the earlier ones (best effort, latest first) and rethrows.</summary>
        private static void Act(Action<List<Action>> steps)
        {
            var undo = new List<Action>();
            try
            {
                steps(undo);
            }
            catch
            {
                undo.Reverse();
                foreach (var step in undo) Try(step, null);
                throw;
            }
        }

        /// <summary>Runs it; returns null, or the prefix plus the error message if it threw.</summary>
        private static string Try(Action action, string prefix)
        {
            try
            {
                action();
                return null;
            }
            catch (Exception ex)
            {
                return prefix + ex.Message;
            }
        }

        private void SwitchOn(Entity row, string column, List<Action> undo)
        {
            if (!row.Contains(column) || row.Get<bool>(column)) return;
            SetBoolean(row.LogicalName, row.Id, column, true);
            undo.Add(() => SetBoolean(row.LogicalName, row.Id, column, false));
        }

        /// <summary>Assigns a row to the caller, unless they already own it.</summary>
        private void TakeOver(EntityReference row, EntityReference owner, UserOption caller, List<Action> undo)
        {
            if (owner.Id == caller.Id) return;
            Journal?.Borrowed(row, owner, caller, row.Name);
            try
            {
                SetOwner(row, new EntityReference("systemuser", caller.Id));
            }
            catch
            {
                Journal?.Returned(row); // never assigned
                throw;
            }

            undo.Add(() =>
            {
                SetOwner(row, owner);
                Journal?.Returned(row);
            });
        }

        private string GiveBack(EntityReference row, EntityReference owner, UserOption caller, string what) => owner.Id == caller.Id ? null : Try(() =>
        {
            SetOwner(row, owner);
            Journal?.Returned(row);
        }, "Done, but " + what + " could not be given back to " + (owner.Name ?? owner.Id.ToString()) + " (it is still owned by " + caller.Name + "): ");

        private EntityReference ApprovalOwner(Guid approvalId) => service.Retrieve(ApprovalColumns.EntityName, approvalId, new ColumnSet("ownerid")).Get<EntityReference>("ownerid");

        /// <summary>Puts the approval record's owner (who requested it) back if the action changed it.</summary>
        private string KeepRecordOwner(Guid approvalId, EntityReference owner) => owner == null ? null : Try(() =>
        {
            if (ApprovalOwner(approvalId)?.Id != owner.Id) SetOwner(new EntityReference(ApprovalColumns.EntityName, approvalId), owner);
        }, "Done, but could not make sure the approval is still owned by " + (owner.Name ?? owner.Id.ToString()) + ": ");

        /// <summary>Refuses a request answered or reassigned by someone else, or no longer on the current step.</summary>
        private void CheckStillWaiting(PendingRequest request, Entity approval)
        {
            var current = service.Retrieve(RequestEntity, request.RequestId, new ColumnSet("ownerid", "statecode", ApprovalSteps.RequestStep));
            if (current.Get<OptionSetValue>("statecode")?.Value != 0 || current.Get<EntityReference>("ownerid")?.Id != request.Approver.Id) throw new InvalidOperationException("It was answered or reassigned by someone else in the meantime. Refresh and try again.");

            ApprovalSteps.CheckCurrent(current, approval);
        }

        /// <summary>
        /// Refuses a caller who is another approver of it and has not answered: the API is told the approval but not the
        /// request, so it could not tell the caller's own request from this one.
        /// </summary>
        private void CheckNotAlsoApprover(PendingRequest request, UserOption caller)
        {
            if (request.Approver.Id != caller.Id && OtherRequests(request, caller.Id, true).Count > 0)
            {
                throw new InvalidOperationException(caller.Name + " is also an approver of this approval and has not answered yet, so Teams could not " +
                    "tell whose request this answers. Answer or reassign " + caller.Name + "'s own request first.");
            }
        }

        /// <summary>Refuses a new approver who already has an open request on the approval (Teams refuses that).</summary>
        private void CheckNotInSteps(PendingRequest request, UserOption newApprover)
        {
            var steps = OtherRequests(request, newApprover.Id, false).Select(other => (other.Get<int?>(ApprovalSteps.RequestStep) ?? 0) + 1).ToList();
            if (steps.Count > 0) throw new InvalidOperationException(InStepsMessage(newApprover.Name, request.Sequential || steps.Any(step => step > 1) ? steps.Min() : (int?)null));
        }

        private static string InStepsMessage(string name, int? step) => (name ?? "They") + " is already "
            + (step.HasValue ? "on step " + step + " of this approval" : "an approver of this approval") + ", and Teams won't reassign to someone already in its steps. Pick someone else.";

        /// <summary>The user's other active requests on the request's approval.</summary>
        private DataCollection<Entity> OtherRequests(PendingRequest request, Guid userId, bool justOne)
        {
            var query = Query(RequestEntity, justOne ? new ColumnSet(false) : new ColumnSet(ApprovalSteps.RequestStep), ("statecode", 0), (RequestApprovalLookup, request.ApprovalId), ("ownerid", userId));
            query.Criteria.AddCondition("msdyn_flow_approvalrequestid", ConditionOperator.NotEqual, request.RequestId);
            if (justOne) query.TopCount = 1;
            return service.RetrieveMultiple(query).Entities;
        }

        private int CountResponses(Guid approvalId, UserOption user) =>
            service.RetrieveMultiple(Query(ResponseEntity, new ColumnSet(false), (ResponseApprovalLookup, approvalId), ("ownerid", user.Id))).Entities.Count;

        /// <summary>Checks once a second, for up to <see cref="waitSeconds"/>, until true. A failed check counts as false.</summary>
        private static bool WaitUntil(Func<bool> done)
        {
            for (var second = 0; ; second++)
            {
                try
                {
                    if (done()) return true;
                }
                catch
                {
                    // The action itself worked; a failed check must not stop the row being given back.
                }

                if (second >= waitSeconds) return false;
                Thread.Sleep(1000);
            }
        }

        /// <summary>The approval request table's Allow Reassignment column, if it has one (looked up once).</summary>
        private string RequestAllowReassignColumn()
        {
            if (requestAllowReassignLooked) return requestAllowReassignColumn;
            requestAllowReassignLooked = true;
            var metadata = ((RetrieveEntityResponse)service.Execute(new RetrieveEntityRequest { LogicalName = RequestEntity, EntityFilters = EntityFilters.Attributes })).EntityMetadata;
            return requestAllowReassignColumn = metadata.Attributes.OfType<BooleanAttributeMetadata>()
                .FirstOrDefault(attribute => attribute.LogicalName.EndsWith("allowreassignment", StringComparison.Ordinal) && attribute.IsValidForUpdate == true)?.LogicalName;
        }

        private void SetBoolean(string entity, Guid id, string column, bool value) => service.Update(new Entity(entity, id) { [column] = value });

        private void SetOwner(EntityReference row, EntityReference owner) =>
            service.Update(new Entity(row.LogicalName, row.Id) { ["ownerid"] = new EntityReference(owner.LogicalName ?? "systemuser", owner.Id) });

        // ------------------------------------------------------------ Teams Approvals API

        private static void Send(HttpMethod method, string path, string body, string accessToken)
        {
            using (var message = new HttpRequestMessage(method, path))
            {
                message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
                message.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
                message.Headers.Add("x-ms-client-request-id", Guid.NewGuid().ToString()); // the API refuses calls without one
                if (body != null) message.Content = new StringContent(body, Encoding.UTF8, "application/json");
                using (var response = Http.SendAsync(message).GetAwaiter().GetResult())
                {
                    if (response.IsSuccessStatusCode) return;
                    var details = response.Content.ReadAsStringAsync().GetAwaiter().GetResult();
                    if (details != null && details.IndexOf("ApprovalRequestReassignmentUserCurrentlyInSteps", StringComparison.Ordinal) >= 0)
                    {
                        throw new InvalidOperationException(InStepsMessage("The person picked", null)); // caught before calling, unless it changed meanwhile
                    }

                    throw new InvalidOperationException("The Teams Approvals API refused it (" + (int)response.StatusCode + " " + response.ReasonPhrase + ")."
                        + (string.IsNullOrWhiteSpace(details) ? string.Empty : "\n" + details));
                }
            }
        }
    }
}
