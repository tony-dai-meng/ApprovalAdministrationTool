using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.RegularExpressions;
using static ApprovalAdministrationTool.Services.Xrm;

namespace ApprovalAdministrationTool.Services
{
    /// <summary>
    /// Reminds an approver of an approval waiting on them with an email from the admin's own mailbox, through Microsoft
    /// Graph (as the admin: a delegated token, Mail.Send). The subject and message are templates the admin can edit, with
    /// placeholders such as [Approver] and [Title] filled in for each approver. Nothing in Dataverse changes. No UI code:
    /// call from inside WorkAsync.
    /// </summary>
    internal sealed class ReminderService
    {
        public const string GraphResource = "https://graph.microsoft.com";
        public const string DefaultSubject = "Reminder: [Title] is waiting on your response";
        public const string DefaultMessage = "Hi [First name],\n\nThe approval \"[Title]\" is still waiting on your response. You can respond here: [Link]\n"
            + "(or in the Approvals app in Teams).\n\nThank you,\n[Sender]";

        /// <summary>The placeholders a template can use, as typed.</summary>
        public static readonly string[] Placeholders = { "[First name]", "[Approver]", "[Title]", "[Link]", "[Sender]" };

        private static readonly HttpClient Http = new HttpClient { BaseAddress = new Uri(GraphResource) };
        private readonly string accessToken;

        public ReminderService(string accessToken) => this.accessToken = accessToken ?? throw new ArgumentNullException(nameof(accessToken));

        /// <summary>The page in Power Automate listing the approvals the signed-in person has received.</summary>
        public static string ReceivedApprovalsLink(string environmentId) => "https://make.powerautomate.com/environments/" + Uri.EscapeDataString(environmentId ?? string.Empty) + "/approvals/received";

        /// <summary>
        /// The template with its placeholders (any case) filled in: as plain text, or as HTML for the email (the text and
        /// values HTML-encoded, line breaks kept and [Link] clickable).
        /// </summary>
        public static string Fill(string template, string approver, string title, string sender, string link, bool html)
        {
            string Encode(string value) => html ? WebUtility.HtmlEncode(value) : value;
            var name = string.IsNullOrWhiteSpace(approver) ? "there" : approver.Trim();
            var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["First name"] = Encode(name.Split(' ')[0]), ["Approver"] = Encode(name), ["Title"] = Encode(string.IsNullOrWhiteSpace(title) ? "(untitled)" : title),
                ["Sender"] = Encode(string.IsNullOrWhiteSpace(sender) ? "an administrator" : sender), ["Link"] = html ? "<a href=\"" + WebUtility.HtmlEncode(link) + "\">" + WebUtility.HtmlEncode(link) + "</a>" : link,
            };
            var text = Regex.Replace(Encode((template ?? string.Empty).Replace("\r\n", "\n")), @"\[(First name|Approver|Title|Link|Sender)\]", match => values[match.Groups[1].Value], RegexOptions.IgnoreCase);
            return html ? text.Replace("\n", "<br>") : text;
        }

        /// <summary>
        /// Emails the approver (<paramref name="approverObjectId"/>, an Entra ID object ID) from the admin's mailbox, with
        /// the subject and HTML body given. Returns the address it went to.
        /// </summary>
        public string Send(Guid approverObjectId, string subject, string htmlBody)
        {
            var refusals = new List<string>();
            var user = TrySend(HttpMethod.Get, "/v1.0/users/" + approverObjectId + "?$select=mail,userPrincipalName", null, refusals, "approver's email address");
            var address = user == null ? null : Field(user, "mail") ?? Field(user, "userPrincipalName");
            if (user != null && address == null) refusals.Add("approver's email address: they have none.");
            if (address != null && TrySend(HttpMethod.Post, "/v1.0/me/sendMail", "{\"message\":{\"subject\":" + Json((subject ?? string.Empty).Replace("\r", " ").Replace("\n", " "))
                + ",\"body\":{\"contentType\":\"HTML\",\"content\":" + Json(htmlBody) + "},\"toRecipients\":[{\"emailAddress\":{\"address\":" + Json(address) + "}}]},\"saveToSentItems\":true}", refusals, "email") != null)
                return address;

            throw new InvalidOperationException("Microsoft Graph refused the reminder, so nothing was sent. Your sign-in may not be allowed to send email (Mail.Send) "
                + "or to read the approver's email address.\n" + string.Join("\n", refusals));
        }

        /// <summary>The first string value of <paramref name="name"/> in a JSON reply, or null.</summary>
        private static string Field(string json, string name) => Regex.Match(json, "\"" + Regex.Escape(name) + "\"\\s*:\\s*\"([^\"]+)\"") is var match && match.Success ? match.Groups[1].Value : null;

        /// <summary>Sends one Graph request. Returns the reply, or null (with the reason added to <paramref name="refusals"/>) if Graph refused it.</summary>
        private string TrySend(HttpMethod method, string path, string body, List<string> refusals, string step)
        {
            using (var request = new HttpRequestMessage(method, path) { Content = body == null ? null : new StringContent(body, Encoding.UTF8, "application/json") })
            {
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
                request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
                using (var response = Http.SendAsync(request).GetAwaiter().GetResult())
                {
                    var text = response.Content == null ? string.Empty : response.Content.ReadAsStringAsync().GetAwaiter().GetResult() ?? string.Empty;
                    if (response.IsSuccessStatusCode) return text;
                    var reason = Field(text, "message");
                    refusals.Add(step + ": " + (int)response.StatusCode + " " + response.ReasonPhrase + (reason == null ? string.Empty : " (" + (reason.Length > 160 ? reason.Substring(0, 160) + "..." : reason) + ")"));
                    return null;
                }
            }
        }
    }
}
