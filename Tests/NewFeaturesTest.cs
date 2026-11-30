using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using System.Xml.Serialization;
using Microsoft.Crm.Sdk.Messages;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Query;
using Label = System.Windows.Forms.Label;

[assembly: System.Runtime.Versioning.TargetFramework(".NETFramework,Version=v4.8", FrameworkDisplayName = ".NET Framework 4.8")]

// Custom responses, approvals that wait for everyone, the System Administrator check, the record of borrowed rows,
// the checks before a batch and the batch journal,
// and Remind (an email through Microsoft Graph, worded from an editable template). Dataverse and the HTTP APIs are faked.

class Http : HttpMessageHandler
{
    public List<string> Log = new List<string>(); public List<string> Bodies = new List<string>();
    // Requests whose path starts with one of these are refused (403), like a sign-in without that Graph permission.
    public List<string> Refuse = new List<string>();
    // The one-on-one chat that already exists, if any (posting to any other chat ID gets 404).
    public string ExistingChat;
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken c)
    {
        var path = Uri.UnescapeDataString(r.RequestUri.AbsolutePath);
        Log.Add(r.Method + " " + path);
        Bodies.Add(r.Content == null ? "" : r.Content.ReadAsStringAsync().Result);
        HttpResponseMessage Reply(HttpStatusCode code, string json) => new HttpResponseMessage(code) { Content = new StringContent(json) };
        if (Refuse.Any(prefix => path.StartsWith(prefix)))
            return Task.FromResult(Reply(HttpStatusCode.Forbidden, "{\"error\":{\"code\":\"Forbidden\",\"message\":\"Missing scope permissions on the request.\"}}"));
        if (path == "/v1.0/chats")
            return Task.FromResult(Reply(HttpStatusCode.Created, "{\"@odata.context\":\"x\",\"id\":\"19:abc_def@unq.gbl.spaces\",\"chatType\":\"oneOnOne\"}"));
        if (path.StartsWith("/v1.0/chats/") && path != "/v1.0/chats/19:abc_def@unq.gbl.spaces/messages" && path != "/v1.0/chats/" + ExistingChat + "/messages")
            return Task.FromResult(Reply(HttpStatusCode.NotFound, "{\"error\":{\"code\":\"NotFound\",\"message\":\"Chat not found\"}}"));
        if (path.StartsWith("/v1.0/users/"))
            return Task.FromResult(Reply(HttpStatusCode.OK, "{\"mail\":\"ben@contoso.test\",\"userPrincipalName\":\"ben@contoso.test\"}"));
        if (path == "/v1.0/me/sendMail")
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Accepted));
        return Task.FromResult(Reply(HttpStatusCode.Created, "{}"));
    }
}

// One "everyone must approve" approval with Ann (answered Approve) and Ben (waiting), plus admin role data.
class Org : IOrganizationService
{
    public Guid Approval = Guid.NewGuid(), Ann = Guid.NewGuid(), Ben = Guid.NewGuid(), Admin = Guid.NewGuid(), RAnn = Guid.NewGuid(), RBen = Guid.NewGuid();
    public bool AdminDirect, AdminThroughTeam; public List<string> Log = new List<string>(); public Dictionary<Guid, Guid> Owners = new Dictionary<Guid, Guid>();
    public int Responses, ApprovalState;
    Entity Req(Guid id, Guid owner)
    {
        var e = new Entity("msdyn_flow_approvalrequest", id);
        e["msdyn_flow_approvalrequest_approval"] = new EntityReference("msdyn_flow_approval", Approval);
        e["ownerid"] = new EntityReference("systemuser", Owners.TryGetValue(id, out var o) ? o : owner) { Name = owner == Ann ? "Ann" : "Ben" };
        e["msdyn_flow_approvalrequest_stepnumber"] = 0;
        e["msdyn_flow_approvalrequest_options"] = "[\"Approve\",\"Reject\"]";
        e["statecode"] = new OptionSetValue(0);
        e["approval.msdyn_flow_approval_currentstepnumber"] = new AliasedValue("msdyn_flow_approval", "msdyn_flow_approval_currentstepnumber", 0);
        e["approval.msdyn_flow_approval_modeltype"] = new AliasedValue("msdyn_flow_approval", "msdyn_flow_approval_modeltype", "msdyn_flow_awaitallapprovalmodel");
        return e;
    }
    public Entity Retrieve(string n, Guid id, ColumnSet c)
    {
        if (n == "msdyn_flow_approvalrequest") return Req(id, id == RAnn ? Ann : Ben);
        if (n == "systemuser") { var u = new Entity(n, id); u["fullname"] = "Ada Admin"; return u; }
        var e = new Entity(n, id); e["ownerid"] = new EntityReference("systemuser", Ann); e["msdyn_flow_approval_currentstepnumber"] = 0; e["statecode"] = new OptionSetValue(ApprovalState); return e;
    }
    public EntityCollection RetrieveMultiple(QueryBase q)
    {
        var x = (QueryExpression)q;
        if (x.EntityName == "msdyn_flow_approvalrequest")
        {
            if (x.Criteria.Conditions.Any(c => c.AttributeName == "ownerid")) return new EntityCollection(); // no other request of the caller
            return new EntityCollection(new List<Entity> { Req(RAnn, Ann), Req(RBen, Ben) });
        }
        if (x.EntityName == "msdyn_flow_approvalresponse")
        {
            if (x.Criteria.Conditions.Any(c => c.AttributeName == "ownerid")) { var list = new EntityCollection(); for (var i = 0; i < Responses; i++) list.Entities.Add(new Entity(x.EntityName, Guid.NewGuid())); return list; }
            var r = new Entity(x.EntityName, Guid.NewGuid());
            r["msdyn_flow_approvalresponse_approval"] = new EntityReference("msdyn_flow_approval", Approval);
            r["msdyn_flow_approvalresponse_stepnumber"] = 0; r["msdyn_flow_approvalresponse_response"] = "Approve"; r["ownerid"] = new EntityReference("systemuser", Ann);
            return new EntityCollection(new List<Entity> { r });
        }
        if (x.EntityName == "role")
        {
            var viaTeam = x.LinkEntities[0].LinkToEntityName == "teamroles";
            return (viaTeam ? AdminThroughTeam : AdminDirect) ? new EntityCollection(new List<Entity> { new Entity("role", Guid.NewGuid()) }) : new EntityCollection();
        }
        if (x.EntityName == "systemuser")
        {
            var ids = x.Criteria.Conditions.First(c => c.AttributeName == "systemuserid").Values.Cast<Guid>();
            return new EntityCollection(ids.Where(id => id != Ben).Select(id => { var u = new Entity("systemuser", id); u["azureactivedirectoryobjectid"] = new Guid(id.ToByteArray().Reverse().ToArray()); return u; }).ToList());
        }
        return new EntityCollection();
    }
    public void Update(Entity e) { Log.Add("Update " + e.LogicalName + " owner " + ((EntityReference)e["ownerid"]).Id); Owners[e.Id] = ((EntityReference)e["ownerid"]).Id; if (e.LogicalName == "msdyn_flow_approvalrequest" && Owners[e.Id] == Admin) Responses++; }
    public Guid Create(Entity e) => throw new NotImplementedException();
    public void Delete(string a, Guid b) => throw new NotImplementedException();
    public OrganizationResponse Execute(OrganizationRequest r)
    {
        if (r is WhoAmIRequest) { var w = new WhoAmIResponse(); w.Results["UserId"] = Admin; w.Results["BusinessUnitId"] = Guid.Empty; w.Results["OrganizationId"] = Guid.Empty; return w; }
        throw new NotImplementedException(r.RequestName);
    }
    public void Associate(string a, Guid b, Relationship c, EntityReferenceCollection d) => throw new NotImplementedException();
    public void Disassociate(string a, Guid b, Relationship c, EntityReferenceCollection d) => throw new NotImplementedException();
}

static class NewFeaturesTest
{
    static int failures;
    static void Check(bool ok, string what) { Console.WriteLine((ok ? "PASS " : "FAIL ") + what); if (!ok) failures++; }
    const BindingFlags F = BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static;
    static IEnumerable<Control> Walk(Control c) { foreach (Control x in c.Controls) { yield return x; foreach (var y in Walk(x)) yield return y; } }
    public static object HeardAction;
    public static void Heard(object sender, object action) { HeardAction = action; }

    public static List<string> JournalLog = new List<string>();
    static void Shot(Control c, string folder, string name)
    {
        c.PerformLayout();
        using (var bmp = new System.Drawing.Bitmap(Math.Max(1, c.Width), Math.Max(1, c.Height))) { c.DrawToBitmap(bmp, new System.Drawing.Rectangle(0, 0, c.Width, c.Height)); bmp.Save(Path.Combine(folder, name)); }
    }

    [STAThread]
    static int Main(string[] args)
    {
        var plugin = Assembly.LoadFrom(args[0]);
        Func<string, Type> T = n => plugin.GetType("ApprovalAdministrationTool." + n, true);
        var reqType = T("Services.PendingRequest"); var svcType = T("Services.ApprovalActionService"); var userType = T("Services.UserOption");

        // ---- custom responses
        Func<string, object> req = options => { var r = Activator.CreateInstance(reqType); reqType.GetProperty("Options").SetValue(r, options); return r; };
        Func<object, bool> isCustom = r => (bool)reqType.GetProperty("IsCustom").GetValue(r);
        Func<object, IEnumerable<string>> choices = r => (IEnumerable<string>)reqType.GetProperty("Choices").GetValue(r);
        var basic = req("[\"Approve\",\"Reject\"]"); var custom = req("[\"Yes, book it\",\"Not this \\\"time\\\"\",\"Ask me later\"]");
        Check(!isCustom(basic) && !isCustom(req(null)) && !isCustom(req("[\"reject\",\"approve\"]")), "Approve/Reject approvals are not custom (any order or case, or no options stored)");
        Check(isCustom(custom) && choices(custom).SequenceEqual(new[] { "Yes, book it", "Not this \"time\"", "Ask me later" }), "custom responses are read from the JSON list: " + string.Join(" | ", choices(custom)));
        Check(isCustom(req("[\"Approve\"]")) && !isCustom(req("not json")), "only Approve is custom; unreadable options count as Approve/Reject");

        var itemType = T("Controls.RespondDialog").GetNestedType("Item", F);
        var items = (System.Collections.IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(itemType));
        items.Add(Activator.CreateInstance(itemType, basic, "Budget  —  Megan", true));
        items.Add(Activator.CreateInstance(itemType, custom, "Trip  —  Sam", true, choices(custom).ToList(), "Approve"));
        var dlg = (Form)Activator.CreateInstance(T("Controls.RespondDialog"), F, null, new object[] { "Approve 2 approvals", "Approve", "explained", "Approve for", items, new List<string>(), new List<string> { "Everyone must respond to \"Budget\": Ann: responded Approve; Ben: waiting." } }, null);
        var h = dlg.Handle; var all = Walk(dlg).ToList(); var ok = all.OfType<Button>().First(b => b.Text == "Approve");
        var combo = all.OfType<ComboBox>().SingleOrDefault();
        Check(combo != null && combo.DropDownStyle == ComboBoxStyle.DropDownList && combo.Items.Count == 3 && combo.SelectedItem == null, "a dropdown of the custom responses, nothing picked when Approve is not one of them");
        Check(!ok.Enabled && ((string)dlg.GetType().GetProperty("WhyNotReady").GetValue(dlg)).Contains("Trip"), "Approve is off until a response is picked for the custom approval");
        combo.SelectedIndex = 0;
        Check(ok.Enabled && (string)dlg.GetType().GetMethod("Response").Invoke(dlg, new[] { custom }) == "Yes, book it", "picking one turns it on, and the picked response is what is sent");
        dlg.StartPosition = FormStartPosition.Manual; dlg.Location = new System.Drawing.Point(-5000, -5000); dlg.ShowInTaskbar = false; dlg.Show(); Application.DoEvents();
        Shot(dlg, args[1], "respond_custom.png");
        var list = all.OfType<CheckedListBox>().Single(); list.SetItemChecked(1, false); combo.SelectedIndex = -1;
        Check(ok.Enabled, "untick the custom approval: no response needed for it");
        Check(all.OfType<Label>().Any(l => l.Text.Contains("Ben: waiting")), "the note on who has and has not responded is shown");
        dlg.GetType().GetProperty("Comments").SetValue(dlg, "Approved by Ada Admin (administrator)");
        Check(all.OfType<TextBox>().Single().Text.StartsWith("Approved by Ada Admin"), "the comment can start filled in");
        dlg.Dispose();
        var preset = (System.Collections.IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(itemType));
        preset.Add(Activator.CreateInstance(itemType, custom, "Trip", true, new List<string> { "Approve", "Escalate" }, "approve"));
        var dlg2 = (Form)Activator.CreateInstance(T("Controls.RespondDialog"), F, null, new object[] { "t", "Approve", "e", "h", preset, new List<string>() }, null);
        h = dlg2.Handle;
        Check((string)Walk(dlg2).OfType<ComboBox>().Single().SelectedItem == "Approve" && Walk(dlg2).OfType<Button>().First(b => b.Text == "Approve").Enabled, "the response named like the button is picked to start with");
        dlg2.Dispose();

        // ---- the Action window: the button names the response picked
        var acting = (System.Collections.IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(itemType));
        acting.Add(Activator.CreateInstance(itemType, custom, "Trip  —  Sam", true, choices(custom).ToList(), null));
        acting.Add(Activator.CreateInstance(itemType, basic, "Budget  —  Megan", true, choices(basic).ToList(), null));
        var dlg3 = (Form)Activator.CreateInstance(T("Controls.RespondDialog"), F, null, new object[] { "Respond to 2 approvals", "Respond", "e", "Respond for", acting, new List<string>() }, null);
        h = dlg3.Handle;
        dlg3.GetType().GetProperty("ButtonNamesResponse").SetValue(dlg3, true);
        dlg3.GetType().GetProperty("ResponseHeading").SetValue(dlg3, "Response");
        var boxes = Walk(dlg3).OfType<ComboBox>().ToList();
        var send = Walk(dlg3).OfType<Button>().Single(b => b.DialogResult == DialogResult.OK);
        Check(boxes.Count == 2 && boxes.All(b => b.SelectedItem == null) && !send.Enabled && send.Text == "Respond", "every approval gets a dropdown, nothing picked, the button says Respond and is off");
        Check(Walk(dlg3).OfType<Label>().Any(l => l.Text == "Response"), "the dropdowns' heading is just Response");
        boxes[0].SelectedIndex = 0; boxes[1].SelectedItem = "Approve";
        Check(send.Enabled && send.Text == "Send responses", "different responses picked: the button says Send responses (" + send.Text + ")");
        Walk(dlg3).OfType<CheckedListBox>().Single().SetItemChecked(1, false);
        Check(send.Text == "Yes, book it", "one response picked: the button is that response (" + send.Text + ")");
        dlg3.Dispose();

        // ---- the panel: Action instead of Approve and Reject for custom responses
        var panel = (Control)Activator.CreateInstance(T("Controls.ActionPanel"));
        panel.Size = new System.Drawing.Size(640, 70); h = panel.Handle;
        panel.GetType().GetProperty("ActionsEnabled").SetValue(panel, true);
        Func<string, Button> btn = text => Walk(panel).OfType<Button>().Single(b => b.Text == text);
        Check(btn("Approve").Visible && btn("Reject").Visible && !btn("Action").Visible, "Approve and Reject show for Approve/Reject approvals");
        var fiveWide = btn("Reassign").Width;
        panel.GetType().GetProperty("CustomResponses").SetValue(panel, true);
        Check(!btn("Approve").Visible && !btn("Reject").Visible && btn("Action").Visible && btn("Action").Enabled, "custom responses: one Action button instead");
        Check(btn("Action").Width > fiveWide && btn("Reassign").Width == btn("Action").Width, "the four buttons on show share the width (" + fiveWide + " -> " + btn("Action").Width + ")");
        object heardAction = null;
        var ev = panel.GetType().GetEvent("ActionRequested"); var actType = ev.EventHandlerType.GetGenericArguments()[0];
        var ps = new[] { System.Linq.Expressions.Expression.Parameter(typeof(object)), System.Linq.Expressions.Expression.Parameter(actType) };
        ev.AddEventHandler(panel, System.Linq.Expressions.Expression.Lambda(ev.EventHandlerType,
            System.Linq.Expressions.Expression.Call(typeof(NewFeaturesTest).GetMethod("Heard"), ps[0], System.Linq.Expressions.Expression.Convert(ps[1], typeof(object))), ps).Compile());
        btn("Action").PerformClick(); heardAction = HeardAction;
        Check(heardAction != null && heardAction.ToString() == "Respond", "Action raises Respond: " + heardAction);
        panel.Dispose();

        // ---- approvals that wait for everyone
        var org = new Org();
        var svc = Activator.CreateInstance(svcType, F, null, new object[] { org }, null);
        var pending = ((System.Collections.IEnumerable)svcType.GetMethod("GetPendingRequests").Invoke(svc, new object[] { new List<Guid> { org.Approval } })).Cast<object>().ToList();
        Check(pending.Count == 1 && (Guid)reqType.GetProperty("RequestId").GetValue(pending[0]) == org.RBen, "Ann already responded, so only Ben's request is left to act on");
        var summary = (string)reqType.GetProperty("ResponseSummary").GetValue(pending[0]);
        Check((bool)reqType.GetProperty("WaitsForAll").GetValue(pending[0]) && summary == "Ann: responded Approve; Ben: waiting", "who has responded and who has not: " + summary);

        // ---- System Administrator check
        Func<object> access = () => svcType.GetMethod("GetAdminAccess").Invoke(svc, null);
        Func<object, bool> isAdmin = a => (bool)a.GetType().GetProperty("IsSystemAdministrator").GetValue(a);
        var a0 = access();
        Check(!isAdmin(a0) && (string)a0.GetType().GetProperty("FullName").GetValue(a0) == "Ada Admin", "no System Administrator role: not an admin (and the name is read for the default comment)");
        org.AdminDirect = true; Check(isAdmin(access()), "System Administrator role given directly: admin");
        org.AdminDirect = false; org.AdminThroughTeam = true; Check(isAdmin(access()), "System Administrator role through a team: admin");

        var actions = (UserControl)Activator.CreateInstance(T("Controls.ActionsControl"));
        actions.Size = new System.Drawing.Size(540, 57); h = actions.Handle; actions.PerformLayout();
        actions.GetType().GetProperty("ActionsEnabled").SetValue(actions, true);
        actions.GetType().GetProperty("DisabledReason").SetValue(actions, "You must be a System Administrator for this environment to use these functions.");
        var reason = Walk(actions).OfType<Label>().Single();
        Shot(actions, args[1], "not_admin.png");
        Check(Walk(actions).OfType<Button>().All(b => !b.Enabled) && reason.Visible && reason.Text.StartsWith("You must be a System Administrator"), "not an admin: every button off, with the reason under them");
        actions.GetType().GetProperty("DisabledReason").SetValue(actions, null);
        Check(Walk(actions).OfType<Button>().All(b => b.Enabled) && !reason.Visible, "admin: buttons follow the selection again, no reason shown");
        var reasonText = T("ApprovalAdminControl").GetField("NotAdministratorReason", F).GetValue(null) as string;
        Check(reasonText == "You must be a System Administrator for this environment to use these functions.", "the reason in the tool: " + reasonText);
        actions.Dispose();

        // ---- borrowed rows: recorded before the row is assigned, removed once it is back
        var journalType = T("Services.IBorrowJournal");
        var journal = Recorder.Make(journalType);
        svcType.GetProperty("Journal").SetValue(svc, journal);
        svcType.GetField("waitSeconds", F).SetValue(null, 0);
        var http = new Http();
        svcType.GetField("Http", F).SetValue(null, new HttpClient(http) { BaseAddress = new Uri("https://approvals.teams.microsoft.com") });
        var admin = Activator.CreateInstance(userType); userType.GetProperty("Id").SetValue(admin, org.Admin); userType.GetProperty("Name").SetValue(admin, "Ada Admin");
        var env = Activator.CreateInstance(T("Services.EnvironmentInfo")); env.GetType().GetProperty("EnvironmentId").SetValue(env, "env-1");
        reqType.GetProperty("ApprovalTitle").SetValue(pending[0], "Budget");
        JournalLog.Clear(); org.Log.Clear();
        var warning = svcType.GetMethod("Respond").Invoke(svc, new[] { pending[0], "Approve", admin, "Approved by Ada Admin", env, "TOKEN" });
        Check(JournalLog.Count == 2 && JournalLog[0].StartsWith("Borrowed " + org.RBen + " from " + org.Ben + " to " + org.Admin + " Budget") && JournalLog[1] == "Returned " + org.RBen,
            "responding records the borrowed request first and forgets it once given back: " + string.Join(" / ", JournalLog));
        Check(org.Log.Count == 2 && org.Log[0].EndsWith(org.Admin.ToString()) && org.Log[1].EndsWith(org.Ben.ToString()), "the request went to the admin and back to Ben: " + string.Join(" / ", org.Log));
        Check(http.Bodies.Last().Contains("\"Response\":\"Approve\"") && http.Bodies.Last().Contains("Approved by Ada Admin"), "Teams was sent the response and the default comment");

        // a custom response is sent as typed
        http.Bodies.Clear(); org.Owners.Clear(); reqType.GetProperty("Options").SetValue(pending[0], "[\"Yes, book it\",\"No\"]");
        svcType.GetMethod("Respond").Invoke(svc, new[] { pending[0], "Yes, book it", admin, "", env, "TOKEN" });
        Check(http.Bodies.Last().Contains("\"Response\":\"Yes, book it\""), "a custom response is sent to Teams as picked");

        // leftovers
        var row = new EntityReference("msdyn_flow_approvalrequest", org.RBen); var ben = new EntityReference("systemuser", org.Ben) { Name = "Ben" };
        org.Owners[org.RBen] = org.Admin;
        var said = (string)svcType.GetMethod("GiveBackLeftover").Invoke(svc, new object[] { row, ben, org.Admin });
        Check(said == "given back to Ben" && org.Owners[org.RBen] == org.Ben, "a row left with the admin is given back: " + said);
        said = (string)svcType.GetMethod("GiveBackLeftover").Invoke(svc, new object[] { row, ben, org.Admin });
        Check(said == "already back with Ben", "one already back is left alone: " + said);
        org.Owners[org.RBen] = Guid.NewGuid();
        said = (string)svcType.GetMethod("GiveBackLeftover").Invoke(svc, new object[] { row, ben, org.Admin });
        Check(said.StartsWith("now owned by someone else"), "one someone else has taken since is left alone: " + said);

        var settingsType = T("Settings"); var rowType = T("BorrowedRow");
        var settings = Activator.CreateInstance(settingsType);
        var rows = (System.Collections.IList)settingsType.GetProperty("BorrowedRows").GetValue(settings);
        var saved = Activator.CreateInstance(rowType); rowType.GetProperty("RowId").SetValue(saved, org.RBen); rowType.GetProperty("Title").SetValue(saved, "Budget"); rowType.GetProperty("BorrowedOn").SetValue(saved, new DateTime(2026, 11, 28, 1, 2, 3, DateTimeKind.Utc)); rows.Add(saved);
        var xml = new StringWriter(); new XmlSerializer(settingsType).Serialize(xml, settings);
        var back = new XmlSerializer(settingsType).Deserialize(new StringReader(xml.ToString()));
        var backRows = (System.Collections.IList)settingsType.GetProperty("BorrowedRows").GetValue(back);
        Check(backRows.Count == 1 && (Guid)rowType.GetProperty("RowId").GetValue(backRows[0]) == org.RBen, "borrowed rows are saved with the settings (XML) and read back");

        // ---- before a batch: every approval is checked first, changing nothing
        org.Owners.Clear(); org.Log.Clear(); http.Log.Clear();
        reqType.GetProperty("Options").SetValue(pending[0], "[\"Approve\",\"Reject\"]");
        object JUser(Guid id, string name) { var u = Activator.CreateInstance(userType); userType.GetProperty("Id").SetValue(u, id); userType.GetProperty("Name").SetValue(u, name); return u; }
        string JPre(object caller, string response = null, object to = null) => (string)svcType.GetMethod("Precheck", new[] { reqType, userType, typeof(string), userType }).Invoke(svc, new[] { pending[0], caller, response, to });
        Check(JPre(admin, "Approve") == null, "a request still waiting passes the check");
        Check(org.Log.Count == 0 && http.Log.Count == 0, "the check changes nothing and calls no API");
        Check(JPre(admin, "Maybe")?.Contains("\"Maybe\" is not one of its responses (Approve, Reject)") == true, "a response it doesn't offer is refused: " + JPre(admin, "Maybe"));
        Check(JPre(admin, null, admin)?.StartsWith("Teams won't reassign an approval to the person doing the reassigning") == true, "reassigning to yourself is refused");
        Check(JPre(admin, null, JUser(Guid.NewGuid(), "Cara")) == null, "reassigning to someone not in its steps passes");
        org.Owners[org.RBen] = org.Ann;
        Check(JPre(admin, "Approve")?.Contains("answered or reassigned by someone else") == true, "one answered or reassigned since it was loaded is refused");
        org.Owners.Clear();
        var jOpenType = T("Services.OpenApproval"); var jOpen = Activator.CreateInstance(jOpenType); jOpenType.GetProperty("ApprovalId").SetValue(jOpen, org.Approval);
        string JPreOpen() => (string)svcType.GetMethod("Precheck", new[] { jOpenType }).Invoke(svc, new[] { jOpen });
        Check(JPreOpen() == null, "an open approval passes the cancel check");
        org.ApprovalState = 1; Check(JPreOpen()?.Contains("already finished") == true, "one finished since is refused for cancel"); org.ApprovalState = 0;

        var jCtl = T("ApprovalAdminControl"); var jBatchType = T("ActionBatch"); var jItemType = T("BatchItem"); var jStateType = T("BatchItemState"); var jActionType = T("Services.ApprovalAction");
        object JItem(string title, string state = "Waiting", string result = null, string response = null)
        {
            var i = Activator.CreateInstance(jItemType);
            jItemType.GetProperty("Title").SetValue(i, title); jItemType.GetProperty("State").SetValue(i, Enum.Parse(jStateType, state));
            jItemType.GetProperty("Result").SetValue(i, result); jItemType.GetProperty("Response").SetValue(i, response); jItemType.GetProperty("ApprovalId").SetValue(i, org.Approval);
            return i;
        }
        object JBatch(string action, params object[] items)
        {
            var b = Activator.CreateInstance(jBatchType); jBatchType.GetProperty("Action").SetValue(b, Enum.Parse(jActionType, action));
            var list = (System.Collections.IList)jBatchType.GetProperty("Items").GetValue(b); foreach (var i in items) list.Add(i);
            return b;
        }
        object JStatic(string name, params object[] a) => jCtl.GetMethod(name, F).Invoke(null, a);
        string JWords(object b) { var w = JStatic("Words", b); return string.Join("|", w.GetType().GetFields().Select(f => f.GetValue(w))); }

        var jRemindBatch = JBatch("Remind", JItem("Budget (Ben)"));
        Check(((string)JStatic("Check", svc, jRemindBatch, ((System.Collections.IList)jBatchType.GetProperty("Items").GetValue(jRemindBatch))[0], pending[0], admin))?.Contains("no Microsoft Entra ID account") == true, "Remind: an approver who can't be emailed is caught before anything is sent");
        Check(((string)JStatic("Check", svc, jRemindBatch, ((System.Collections.IList)jBatchType.GetProperty("Items").GetValue(jRemindBatch))[0], pending[0], JUser(org.Ben, "Ben"))) == "That approver is you, so there is no one to remind.", "Remind: reminding yourself is caught first");
        Check(JWords(JBatch("Approve", JItem("A", response: "Approve"))) == "Approve|Approving|approved", "words for Approve: " + JWords(JBatch("Approve", JItem("A", response: "Approve"))));
        Check(JWords(JBatch("Approve", JItem("A", response: "Yes, book it"))) == "Approve|Responding|answered", "words for Approve with a custom response");
        var jReassignBatch = JBatch("Reassign", JItem("A")); jBatchType.GetProperty("NewApproverName").SetValue(jReassignBatch, "Cara");
        Check(JWords(jReassignBatch) == "Reassign|Reassigning|reassigned to Cara" && JWords(JBatch("Cancel")) == "Cancel approval|Cancelling|cancelled", "words for Reassign and Cancel");

        var jSome = (string)JStatic("Refusal", "approved", new List<string> { "Budget (Ben): it moved on" }, 2);
        Check(jSome == "Nothing has been approved yet. 1 of 3 can't be:\n\nBudget (Ben): it moved on\n\nGo ahead with the other 2?", "some can't be done: nothing done yet, asks about the rest: " + jSome);
        var jNone = (string)JStatic("Refusal", "cancelled", new List<string> { "Budget: finished" }, 0);
        Check(jNone == "Nothing has been cancelled yet. It can't be:\n\nBudget: finished", "none can be done: says so, asks nothing: " + jNone);

        // ---- the batch journal: what a batch jCut short did, and what is left to try jAgain
        var jCut = JBatch("Approve", JItem("A", "Done"), JItem("B", "Started"), JItem("C", "Failed", "boom"), JItem("D"));
        jBatchType.GetProperty("Comments").SetValue(jCut, "Approved by Ada");
        Check(((System.Collections.IList)JStatic("Unfinished", jCut)).Count == 3, "a cut-short Approve: everything not done is left to try again (each is checked first)");
        var jCutRemind = JBatch("Remind", JItem("A", "Done"), JItem("B", "Started"), JItem("C", "Failed", "boom"), JItem("D"));
        Check(((System.Collections.IList)JStatic("Unfinished", jCutRemind)).Count == 2, "a cut-short Remind: one under way may have been sent, so it is not sent again");
        var jSaid2 = (string)JStatic("UnfinishedText", jCut, 3);
        Check(jSaid2.Contains("Approve on 4 approvals") && jSaid2.Contains("✓ A: approved") && jSaid2.Contains("? B: under way when it stopped, so it may have gone through")
            && jSaid2.Contains("✗ C: failed (boom)") && jSaid2.Contains("• D: not started") && jSaid2.Contains("Try the 3 not done again?"), "the cut-short batch is described item by item: " + jSaid2.Replace("\n", " / "));
        var jAgain = JStatic("Retry", jCut, ((System.Collections.IEnumerable)JStatic("Unfinished", jCut)).Cast<object>());
        var jAgainItems = ((System.Collections.IList)jBatchType.GetProperty("Items").GetValue(jAgain)).Cast<object>().ToList();
        Check(jAgainItems.Count == 3 && jAgainItems.All(i => jItemType.GetProperty("State").GetValue(i).ToString() == "Waiting" && jItemType.GetProperty("Result").GetValue(i) == null)
            && (string)jBatchType.GetProperty("Comments").GetValue(jAgain) == "Approved by Ada", "trying again makes a fresh batch with the same comment, items not started");

        var jWithBatch = Activator.CreateInstance(settingsType);
        ((System.Collections.IList)settingsType.GetProperty("Batches").GetValue(jWithBatch)).Add(jCut);
        var jXml2 = new StringWriter(); new XmlSerializer(settingsType).Serialize(jXml2, jWithBatch);
        var jBackBatch = ((System.Collections.IList)settingsType.GetProperty("Batches").GetValue(new XmlSerializer(settingsType).Deserialize(new StringReader(jXml2.ToString()))))[0];
        var jBackItems = ((System.Collections.IList)jBatchType.GetProperty("Items").GetValue(jBackBatch)).Cast<object>().ToList();
        Check(jBatchType.GetProperty("Action").GetValue(jBackBatch).ToString() == "Approve" && jBackItems.Count == 4 && jItemType.GetProperty("State").GetValue(jBackItems[2]).ToString() == "Failed"
            && (string)jItemType.GetProperty("Result").GetValue(jBackItems[2]) == "boom", "the batch journal is saved with the settings (XML) and read back");

        // ---- Remind: always an email from the admin's mailbox, worded from an editable template
        var remType = T("Services.ReminderService");
        var benAad = Guid.NewGuid();
        var rem = Activator.CreateInstance(remType, "GRAPH");
        var link = (string)remType.GetMethod("ReceivedApprovalsLink").Invoke(null, new object[] { "env-1" });
        string FillT(string template, bool html) => (string)remType.GetMethod("Fill").Invoke(null, new object[] { template, "Ben Smith", "Budget <Q3>", "Tony Dai", link, html });
        string Const(string name) => (string)remType.GetField(name).GetValue(null);
        Http Graph(Action<Http> setup) { var h = new Http(); setup(h); remType.GetField("Http", F).SetValue(null, new HttpClient(h) { BaseAddress = new Uri("https://graph.microsoft.com") }); return h; }

        Check(FillT("Hi [First name] ([approver]), [Title] from [Sender]: [Link] [Unknown]", false) == "Hi Ben (Ben Smith), Budget <Q3> from Tony Dai: " + link + " [Unknown]",
            "placeholders are filled in (any case); unknown ones are left alone: " + FillT("Hi [First name] ([approver]), [Title] from [Sender]: [Link] [Unknown]", false));
        var html = FillT("Hi [First name] & co,\r\n[Title]\n[Link]", true);
        Check(html == "Hi Ben &amp; co,<br>Budget &lt;Q3&gt;<br><a href=\"" + link + "\">" + link + "</a>", "as HTML the text and values are encoded, line breaks kept and the link clickable: " + html);
        var defaultText = (string)remType.GetMethod("Fill").Invoke(null, new object[] { Const("DefaultMessage"), "Ben Smith", "Budget", "Tony Dai", link, false });
        Check(defaultText.StartsWith("Hi Ben,") && defaultText.Contains("\"Budget\"") && defaultText.Contains(link) && defaultText.EndsWith("Tony Dai") && !defaultText.Contains("["), "the default message fills every placeholder: " + defaultText);
        Check(((string[])remType.GetField("Placeholders").GetValue(null)).SequenceEqual(new[] { "[First name]", "[Approver]", "[Title]", "[Link]", "[Sender]" }), "the placeholders offered");

        var graph = Graph(h => h.Refuse.Add("/v1.0/chats"));
        var sentTo = (string)remType.GetMethod("Send").Invoke(rem, new object[] { benAad, "Reminder: Budget <Q3>\r\nis waiting", "<p>Hi Ben</p>" });
        Check(sentTo == "ben@contoso.test", "returns the address the reminder went to: " + sentTo);
        Check(graph.Log.SequenceEqual(new[] { "GET /v1.0/users/" + benAad, "POST /v1.0/me/sendMail" }), "only looks up the address and sends the email, no Teams chats: " + string.Join(" / ", graph.Log));
        var mailBody = graph.Bodies.Last();
        Check(mailBody.Contains("\"address\":\"ben@contoso.test\"") && mailBody.Contains("\"subject\":\"Reminder: Budget <Q3>  is waiting\"") && mailBody.Contains("<p>Hi Ben</p>") && mailBody.Contains("\"contentType\":\"HTML\""),
            "the email has the subject (on one line), the HTML message and the approver's address: " + mailBody);

        // Mail.Send refused: one error with the refusal, nothing sent.
        graph = Graph(h => h.Refuse.Add("/v1.0/me"));
        try { remType.GetMethod("Send").Invoke(rem, new object[] { benAad, "s", "b" }); Check(false, "a refused email is an error"); }
        catch (TargetInvocationException ex)
        {
            var m = ex.InnerException.Message;
            Check(m.Contains("nothing was sent") && m.Contains("email: 403") && m.Contains("Missing scope") && m.Contains("Mail.Send"), "a refused email is one error with the reason: " + m.Replace("\n", " | "));
        }

        // The Remind window: starts on the template, previews it for the first approver ticked, inserts placeholders, resets.
        var dlgType = T("Controls.ReminderDialog"); var remItemType = T("Controls.RespondDialog+Item");
        var remItems = Array.CreateInstance(remItemType, 2);
        remItems.SetValue(Activator.CreateInstance(remItemType, "Ben Smith", "Budget (Ben Smith)", true), 0);
        remItems.SetValue(Activator.CreateInstance(remItemType, "Ann Lee", "Budget (Ann Lee)", true), 1);
        Func<object, string, string> previewFill = (value, template) => (string)remType.GetMethod("Fill").Invoke(null, new object[] { template, value, "Budget", "Tony Dai", link, false });
        using (var remDlg = (Form)Activator.CreateInstance(dlgType, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, new object[] { "Remind about \"Budget\"", "Saved [Title]", "Hi [First name]\nbye",
            Const("DefaultSubject"), Const("DefaultMessage"), (IReadOnlyList<string>)remType.GetField("Placeholders").GetValue(null), remItems, new List<string>(), new List<string>(), previewFill }, null))
        {
            var handle = remDlg.Handle;
            string P(string name) => (string)dlgType.GetProperty(name).GetValue(remDlg);
            Check(P("Subject") == "Saved [Title]" && P("Message") == "Hi [First name]\nbye", "starts on the saved subject and message");
            Check(P("Preview") == "Subject: Saved Budget\r\n\r\nHi Ben\r\nbye", "previews it for the first approver ticked: " + P("Preview"));
            var box = (TextBox)remDlg.Controls.Find("messageBox", true)[0];
            box.SelectionStart = box.TextLength;
            typeof(Button).GetMethod("OnClick", F).Invoke(remDlg.Controls.Find("insertSender", true)[0], new object[] { EventArgs.Empty });
            Check(P("Message") == "Hi [First name]\nbye[Sender]" && P("Preview").EndsWith("byeTony Dai"), "a placeholder button inserts at the cursor and the preview follows: " + P("Message"));
            var remList = Walk(remDlg).OfType<CheckedListBox>().Single();
            remList.SetItemChecked(0, false);
            Check(P("Preview").Contains("Hi Ann"), "unticking the first approver previews the next one");
            remList.SetItemChecked(1, false);
            Check((string)dlgType.GetProperty("WhyNotReady").GetValue(remDlg) == "Tick at least one approver.", "nothing ticked: Send is off");
            remList.SetItemChecked(1, true);
            Check((string)dlgType.GetProperty("WhyNotReady").GetValue(remDlg) == null && ((List<string>)dlgType.GetMethod("Selected").MakeGenericMethod(typeof(string)).Invoke(remDlg, null)).SequenceEqual(new[] { "Ann Lee" }), "Selected is who is ticked");
            var reset = (LinkLabel)remDlg.Controls.Find("resetLink", true)[0];
            typeof(LinkLabel).GetMethod("OnLinkClicked", F).Invoke(reset, new object[] { new LinkLabelLinkClickedEventArgs(reset.Links[0]) });
            Check(P("Subject") == Const("DefaultSubject") && P("Message") == Const("DefaultMessage"), "Reset puts back the tool's own wording");
            ((TextBox)remDlg.Controls.Find("subjectBox", true)[0]).Text = " ";
            Check((string)dlgType.GetProperty("WhyNotReady").GetValue(remDlg) == "Type a subject.", "an empty subject: Send is off");
        }

        // The saved default reminder survives the settings' XML round trip, line breaks included.
        settingsType.GetProperty("ReminderSubject").SetValue(settings, "Nudge: [Title]");
        settingsType.GetProperty("ReminderMessage").SetValue(settings, "Hi [First name]\n\nPlease respond.");
        xml = new StringWriter(); new XmlSerializer(settingsType).Serialize(xml, settings);
        back = new XmlSerializer(settingsType).Deserialize(new StringReader(xml.ToString()));
        Check((string)settingsType.GetProperty("ReminderSubject").GetValue(back) == "Nudge: [Title]" && (string)settingsType.GetProperty("ReminderMessage").GetValue(back) == "Hi [First name]\n\nPlease respond.",
            "the default reminder is saved with the settings and read back");
        var ids = (System.Collections.IDictionary)svcType.GetMethod("GetEntraObjectIds").Invoke(svc, new object[] { new[] { org.Admin, org.Ben } });
        Check(ids.Contains(org.Admin) && !ids.Contains(org.Ben), "Entra ID object IDs are looked up; someone without one is left out");

        Console.WriteLine(failures == 0 ? "ALL PASSED" : failures + " FAILED");
        return failures;
    }
}

// Records IBorrowJournal calls (the interface is internal to the plugin, so it is implemented with a DispatchProxy-style
// type emitted at run time).
public static class Recorder
{
    public static object Make(Type iface)
    {
        var asm = System.Reflection.Emit.AssemblyBuilder.DefineDynamicAssembly(new AssemblyName("Recorder"), System.Reflection.Emit.AssemblyBuilderAccess.Run);
        var mod = asm.DefineDynamicModule("Recorder");
        // The plugin's internal interface can only be implemented by an assembly it trusts; IgnoresAccessChecksTo makes the runtime allow it.
        var ignore = typeof(Recorder).Assembly.GetType("System.Runtime.CompilerServices.IgnoresAccessChecksToAttribute");
        asm.SetCustomAttribute(new System.Reflection.Emit.CustomAttributeBuilder(ignore.GetConstructor(new[] { typeof(string) }), new object[] { iface.Assembly.GetName().Name }));
        var tb = mod.DefineType("JournalRecorder", TypeAttributes.Public | TypeAttributes.Class, typeof(object), new[] { iface });
        foreach (var m in iface.GetMethods())
        {
            var ps = m.GetParameters();
            var mb = tb.DefineMethod(m.Name, MethodAttributes.Public | MethodAttributes.Virtual | MethodAttributes.HideBySig | MethodAttributes.NewSlot | MethodAttributes.Final, m.ReturnType, ps.Select(p => p.ParameterType).ToArray());
            var il = mb.GetILGenerator();
            il.Emit(System.Reflection.Emit.OpCodes.Ldstr, m.Name);
            il.Emit(System.Reflection.Emit.OpCodes.Ldc_I4, ps.Length);
            il.Emit(System.Reflection.Emit.OpCodes.Newarr, typeof(object));
            for (var i = 0; i < ps.Length; i++)
            {
                il.Emit(System.Reflection.Emit.OpCodes.Dup); il.Emit(System.Reflection.Emit.OpCodes.Ldc_I4, i); il.Emit(System.Reflection.Emit.OpCodes.Ldarg, i + 1);
                if (ps[i].ParameterType.IsValueType) il.Emit(System.Reflection.Emit.OpCodes.Box, ps[i].ParameterType);
                il.Emit(System.Reflection.Emit.OpCodes.Stelem_Ref);
            }
            il.Emit(System.Reflection.Emit.OpCodes.Call, typeof(Recorder).GetMethod("Called"));
            il.Emit(System.Reflection.Emit.OpCodes.Ret);
            tb.DefineMethodOverride(mb, m);
        }
        return Activator.CreateInstance(tb.CreateType());
    }

    public static void Called(string name, object[] args)
    {
        string Id(object o) => o is EntityReference r ? r.Id.ToString() : o?.GetType().GetProperty("Id")?.GetValue(o)?.ToString() ?? o?.ToString();
        NewFeaturesTest.JournalLog.Add(name == "Borrowed" ? "Borrowed " + Id(args[0]) + " from " + Id(args[1]) + " to " + Id(args[2]) + " " + args[3] : "Returned " + Id(args[0]));
    }
}

namespace System.Runtime.CompilerServices
{
    [AttributeUsage(AttributeTargets.Assembly, AllowMultiple = true)]
    public class IgnoresAccessChecksToAttribute : Attribute
    {
        public IgnoresAccessChecksToAttribute(string assemblyName) { AssemblyName = assemblyName; }
        public string AssemblyName { get; }
    }
}
