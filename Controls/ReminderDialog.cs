using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Windows.Forms;

namespace ApprovalAdministrationTool.Controls
{
    /// <summary>
    /// The Remind window: the email's subject and message as templates with placeholders such as [Approver] (buttons insert
    /// them at the cursor), a preview filled in for the first approver ticked, and who to remind. Starts on the saved
    /// default; Reset puts back the tool's own wording.
    /// </summary>
    internal sealed class ReminderDialog : Form
    {
        private readonly TextBox subjectBox = new TextBox { Dock = DockStyle.Fill, Name = "subjectBox" };
        private readonly TextBox messageBox = new TextBox { Dock = DockStyle.Fill, Multiline = true, AcceptsReturn = true, ScrollBars = ScrollBars.Vertical, Height = 150, Name = "messageBox" };
        private readonly TextBox previewBox = new TextBox { Dock = DockStyle.Fill, Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical, Height = 130, Name = "previewBox" };
        private readonly CheckedListBox list = new CheckedListBox { Dock = DockStyle.Fill, CheckOnClick = true, IntegralHeight = false, Height = 90 };
        private readonly Button okButton = new Button { Text = "Send reminder", DialogResult = DialogResult.OK, AutoSize = true };
        private readonly Func<object, string, string> fill;
        private TextBox lastFocused;

        /// <param name="subject">The subject template to start with.</param>
        /// <param name="message">The message template to start with.</param>
        /// <param name="defaultSubject">The tool's own subject, put back by Reset.</param>
        /// <param name="defaultMessage">The tool's own message, put back by Reset.</param>
        /// <param name="placeholders">The placeholders to offer, as typed (e.g. "[Title]").</param>
        /// <param name="items">Who can be reminded.</param>
        /// <param name="fill">Fills a template in as plain text for an item's <see cref="RespondDialog.Item.Value"/>, for the preview.</param>
        public ReminderDialog(string title, string subject, string message, string defaultSubject, string defaultMessage, IReadOnlyList<string> placeholders,
            IEnumerable<RespondDialog.Item> items, IReadOnlyList<string> skipped, IReadOnlyList<string> notes, Func<object, string, string> fill)
        {
            this.fill = fill;
            (Text, StartPosition, FormBorderStyle, MinimizeBox, MaximizeBox, ShowInTaskbar) = (title, FormStartPosition.CenterParent, FormBorderStyle.FixedDialog, false, false, false);
            (Font, AutoSize, AutoSizeMode) = (SystemFonts.MessageBoxFont, true, AutoSizeMode.GrowAndShrink);

            var layout = new TableLayoutPanel { AutoSize = true, Padding = new Padding(12), ColumnCount = 1 };
            layout.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 560));
            var insert = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill, Margin = new Padding(0), WrapContents = true };
            insert.Controls.Add(new Label { Text = "Insert:", AutoSize = true, Margin = new Padding(3, 7, 3, 0) });
            foreach (var placeholder in placeholders)
            {
                var button = new Button { Text = placeholder.Replace("&", "&&"), AutoSize = true, Name = "insert" + placeholder.Trim('[', ']').Replace(" ", string.Empty) };
                button.Click += (sender, e) => Insert(placeholder);
                insert.Controls.Add(button);
            }

            var reset = new LinkLabel { Text = "Reset to the tool's default wording", AutoSize = true, Name = "resetLink", Margin = new Padding(3, 7, 3, 0) };
            reset.LinkClicked += (sender, e) => (Subject, Message) = (defaultSubject, defaultMessage);
            insert.Controls.Add(reset);

            foreach (var control in new Control[] { Heading("Subject"), subjectBox, Heading("Message"), messageBox, insert,
                Note("Placeholders in square brackets are filled in for each approver. [Link] opens the approvals they have received."),
                Heading("Preview"), previewBox, Heading("Remind"), list })
                layout.Controls.Add(control);
            foreach (var note in notes ?? Array.Empty<string>()) layout.Controls.Add(Note(note));
            layout.Controls.Add(Note("Each approver gets an email from your mailbox. Nothing in the approval changes. If you change the wording, you are asked whether to keep it as your default."));
            if (skipped.Count > 0) layout.Controls.Add(Note("Skipped: " + string.Join("; ", skipped)));

            var closeButton = new Button { Text = "Close", DialogResult = DialogResult.Cancel, AutoSize = true };
            var buttons = new FlowLayoutPanel { AutoSize = true, FlowDirection = FlowDirection.RightToLeft, Dock = DockStyle.Fill, Margin = new Padding(0, 8, 0, 0) };
            buttons.Controls.Add(closeButton);
            buttons.Controls.Add(okButton);
            layout.Controls.Add(buttons);
            Controls.Add(layout);
            CancelButton = closeButton;

            foreach (var item in items) list.Items.Add(item, item.Ticked);
            (Subject, Message) = (subject, message);
            subjectBox.Enter += (sender, e) => lastFocused = subjectBox;
            messageBox.Enter += (sender, e) => lastFocused = messageBox;
            subjectBox.TextChanged += (sender, e) => UpdateState();
            messageBox.TextChanged += (sender, e) => UpdateState();            list.ItemCheck += (sender, e) => UpdateState(e.Index, e.NewValue);
            UpdateState();
            Shown += (sender, e) => { messageBox.Focus(); messageBox.SelectionStart = 0; };
        }

        /// <summary>The subject template.</summary>
        public string Subject { get => subjectBox.Text; set => subjectBox.Text = (value ?? string.Empty).Replace("\r", string.Empty).Replace("\n", " "); }

        /// <summary>The message template (line breaks as "\n").</summary>
        public string Message { get => messageBox.Text.Replace("\r\n", "\n"); set => messageBox.Text = (value ?? string.Empty).Replace("\r\n", "\n").Replace("\n", "\r\n"); }

        /// <summary>The preview shown (the first approver ticked).</summary>
        public string Preview => previewBox.Text;

        /// <summary>Why Send is off (nothing ticked, or no subject or message), or null.</summary>
        public string WhyNotReady { get; private set; }

        /// <summary>The <see cref="RespondDialog.Item.Value"/> of each ticked item.</summary>
        public List<T> Selected<T>() => list.CheckedItems.Cast<RespondDialog.Item>().Select(item => (T)item.Value).ToList();

        /// <summary>Puts the placeholder at the cursor in the box last used (the message, to start with).</summary>
        private void Insert(string placeholder)
        {
            var box = lastFocused ?? messageBox;
            box.SelectedText = placeholder;
            box.Focus();
        }

        /// <param name="changing">The item whose tick is changing (ItemCheck fires before the change), or -1.</param>
        private void UpdateState(int changing = -1, CheckState newValue = CheckState.Indeterminate)
        {
            var first = list.Items.Cast<RespondDialog.Item>().Where((item, index) => index == changing ? newValue == CheckState.Checked : list.GetItemChecked(index)).FirstOrDefault();
            WhyNotReady = first == null ? "Tick at least one approver." : string.IsNullOrWhiteSpace(Subject) ? "Type a subject." : string.IsNullOrWhiteSpace(Message) ? "Type a message." : null;
            okButton.Enabled = WhyNotReady == null;
            previewBox.Text = first == null ? "(Tick an approver to see the preview.)"
                : "Subject: " + fill(first.Value, Subject) + "\r\n\r\n" + fill(first.Value, Message).Replace("\n", "\r\n");
        }

        private static Label Heading(string text) => new Label { Text = text, AutoSize = true, Font = new Font(SystemFonts.MessageBoxFont, FontStyle.Bold), Margin = new Padding(3, 8, 3, 3) };

        private static Label Note(string text) => new Label { Text = text, AutoSize = true, MaximumSize = new Size(560, 0), ForeColor = SystemColors.GrayText, Margin = new Padding(3, 6, 3, 0), UseMnemonic = false };
    }
}
