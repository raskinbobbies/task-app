# Using Focus and Task together

[Task](https://github.com/raskinbobbies/task-app) decides **what to do next**. [Focus](https://github.com/raskinbobbies/focus-app) holds **the windows and emails you need to do it**.

They are two separate local-first Windows apps — each works fully on its own, and a problem in one never takes down the other. When you turn on the optional bridge, they work together on the same PC without sending any data off your machine.

---

## The daily rhythm

1. **Morning — triage in Task.** Sort new asks from Outlook and Teams one by one (**Keep**, **Tomorrow**, **Done**, **Dismiss**).
2. **During the day — launch from Task.** Press **Launch in Focus** on Task's **Now** card. The focus timer starts immediately, and Task asks Focus to open that task's workspace. (The button reads **Start** when Focus isn't available.)
   - **First time for a task:** Focus shows a small prompt — **New view** (Enter), **Use an existing view**, or **Not now** (Esc). If the task's email is already open in a Focus view, Focus picks that view for you. Creating a new view names it after the task.
   - **Next time you press Launch in Focus:** Focus jumps straight to that task's view (and resumes it if it was parked).
   - **The task's email:** for a task that came from email, Launch in Focus opens or focuses that email in the view every time, including views that are already linked.
   - **Several tasks can share one view** — for example, a single "Client X" view can hold all of your Client X tasks and files.
3. **Stay in flow inside Focus.** While a timer is running (or just ended), Focus shows your active task in two quiet places:
   - **The Task bar** inside the linked view: shows the task title, live countdown and your latest next-step note. Its **Task** dropdown holds **Done**, **Snooze**, **Note…**, **Reply with files…**, and **Keep going** (when the timer reaches zero).
   - **The floating timer chip** on Focus's view switcher pill: click it to open a small popover with **Done**, **Snooze**, **Keep going**, and **Open view** without stealing focus from what you are typing.
   - **Next-step note:** click **Note** (or jot one when snoozing) to leave yourself a one-line reminder. Task saves it on the task and shows it right back in Focus's Task bar next time you start.
   - **Reply with files…:** pick from your open Word, Excel and PowerPoint files, and Task opens an Outlook reply (or reply all) to the task's email with them attached. It is never sent; you finish and send it in Outlook.
4. **Tidy up when you finish.** When you mark a task **Done** (in either Task or Focus), if no other active tasks share that view and you have another view open, Focus shows a quiet toast offering **Park view** or **Close view** — both with **Undo**. Ignore it to keep the view open; Focus never parks or closes a view without your click. If you click **Undo** in Task, Focus dismisses the toast and keeps the view linked.
5. **Turn any tab or email into a task.** Right-click any tab in Focus (web, app, or email) or any email in Focus's Email panel and choose **Make this a task**. Task adds it straight to your active list (or links the existing task if that email is already tracked) and links it to your current Focus view without pulling focus away.
6. **If the other app isn't running:** Task's timer still starts with no delay and shows a quiet line (`Focus isn't running.`), and Focus clears its bar quietly (`Task isn't running.`). Neither app can block or slow down the other.

---

## Turning it on

The bridge is **off by default**. Turn it on in **either** app; the other one picks up the change through `%LOCALAPPDATA%\TaskFocus\bridge.json`:

- In **Task**: **Settings → General → Focus → Connect with Focus**.
- Or in **Focus**: **Settings → General → Connect with Task**.

Both apps must run under the same Windows user account (if only one runs as administrator, Windows blocks the connection and Task shows `Focus isn't running.`).

### Managing linked views, shortcuts, and appearance
- **Rename a view** any time like a normal Focus view.
- **Suggest a view name:** Focus's **Suggest name** button can ask Task's on-device AI model to suggest a short name for a view based on its open tab titles — 100% on your PC, with no extra model download.
- **Keep empty linked views:** a view linked to a task stays open until you close it, even if you close its only email tab.
- **Unlink a view:** right-click the view name in Focus and choose **Forget linked tasks** — the next time you press **Launch in Focus** in Task, Focus will ask again.
- **No shortcut clash out of the box:** Focus defaults to **`Ctrl+Alt+K`** for Quick Switcher and Task defaults to **`Ctrl+Alt+Space`** for Quick Capture, so both work together with no conflict. Both remain remappable in Settings (**Settings → General** in Focus, **Settings → Shortcuts** in Task).
- **Matching Light & Dark appearance:** both apps follow Windows by default. When the bridge is on and you switch Appearance between **Match Windows**, **Light**, or **Dark** in either app's Settings, the other app updates to match automatically. Windows High Contrast always wins.

---

## Privacy & security

The bridge sends nothing off your PC.

- **Local user-only connection:** Task and Focus talk over per-session Windows named pipes (`CurrentUserOnly`), so no other user on the PC and nothing over the network can connect.
- **Minimal data:** only what the bridge needs crosses between the two apps — task ID, title (trimmed to 100 characters), Outlook email ID (for email tasks), timer end time, one-line next-step notes (trimmed to 200 characters), your Light/Dark appearance choice, and (only when Focus asks for a view name suggestion) the open tab titles of that view. No web addresses or browsing history are sent, and Task cannot list your Focus views, read your open tabs, move windows, or open arbitrary programs.
- **File paths, only for Reply with files…:** when you use it, Focus sends the local paths of the files you selected over the current-user pipe, and Task attaches those files to an unsent Outlook reply draft. Network (UNC) and device paths are refused.
- **Hands-off games & full-screen apps:** if a Hands-off app or full-screen game is in front, Focus ignores requests quietly without stealing focus.
- **Outlook categories stay private:** if you have Focus's optional Outlook category syncing turned on, a view created from a task uses a neutral category name (`Task <id>`) until you rename the view yourself, so task titles are not written to your mailbox as category names.
