# Manual tests in XrmToolBox

These checks cover what the automated suites (see [RESULTS.md](RESULTS.md)) can't: the real Dataverse environment, the
Teams Approvals API and Microsoft Graph. Each one starts with a step that changes nothing.

Tested on: ____________  By: ____________  Environment: ____________  Commit: ____________

## 1. Admin check

- [ ] Connect as yourself (a System Administrator). All buttons should work and no reason line should show.
- [ ] If you can, connect once as a user without the role. Every button should be off, with this under them:
  "You must be a System Administrator for this environment to use these functions."

Notes:

## 2. Default comment

- [ ] Tick an open approval and click **Approve**, but **cancel the window**. The comment should start
  "Approved by {your name} (administrator)…".

Notes:

## 3. Custom responses

- [ ] Select an approval with custom responses. Approve and Reject should be replaced by one **Action** button.
- [ ] Click **Action** (cancel the window afterwards). You should get a dropdown of its responses, and the send button
  should stay off until one is picked, then show the response picked.
- [ ] A custom-response approval that waits for all responses should list, in Currently With, the people who haven't
  responded yet (not N/A).
- [ ] To really test it, use an approval of your own, pick a response and send it. This is the one part Teams hasn't
  accepted yet.

Notes:

## 4. "Everyone must approve"

- [ ] One of these approvals should show **N/A** in Currently With.
- [ ] Its Approve window should list who has responded and who is still waiting.

Notes:

## 5. Remind

- [ ] Send a reminder to a colleague who's fine getting one, or a test account. You can't remind yourself.
- [ ] The Remind window opens on your default subject and message. The preview fills in the first approver ticked.
- [ ] The Insert buttons put a placeholder at the cursor, and "Reset to the tool's default wording" puts the original back.
- [ ] Change the wording and send: you're asked whether to make it your default. Say Yes, then open Remind again and
  check it starts on your wording (also after restarting XrmToolBox). Say No another time and check the default is unchanged.
- [ ] The email arrives with the placeholders filled in and a clickable link. It's also in your Sent Items.

Notes:

## 6. Borrowed rows

- Nothing to do. If an action is ever cut off partway, the next connection will offer to give the rows back.

## 7. Checked first, then journalled

- Tick two approvals. In Teams, answer one of them yourself, then click Approve in the tool. Expect "Nothing has been
  approved yet. 1 of 2 can't be:" with the reason, and the choice to go ahead with the other one. Choose No: nothing changes.
- Tick a few and approve them. While it is working, close XrmToolBox. Reopen it and connect to the same environment.
  Expect a list showing what was approved, what was under way and what was not started, and an offer to try the rest.
  Choose Yes: anything that went through after all is reported as no longer waiting, not approved twice.
- Settings\ApprovalAdministrationTool.xml shows the batch under `<Batches>` while it runs, and it is gone when the batch finishes.

## 8. Comments in the flow chart

- Select an approval someone answered with a comment. Expect a blue speech bubble beside their photo. Hover over it:
  their name and the comment appear, and stay until you move off it.
- Someone who answered without a comment, or has not answered, has no bubble.
- Select an approval that was reassigned (twice, if you have one). Expect the first approver at the top of that step marked
  "Reassigned", with an arrow down to each person it went to next.
