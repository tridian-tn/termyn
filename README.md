![Termyn: a fast, low-footprint Windows desktop client for Todoist](assets/social-preview/social-preview.png)

# Termyn

[![CI](https://github.com/tridian-tn/termyn/actions/workflows/ci.yml/badge.svg)](https://github.com/tridian-tn/termyn/actions/workflows/ci.yml)

WinForms on .NET 10, offline-first, keyboard-driven.

Unofficial, and not affiliated with Doist. It talks to the public [Todoist](https://todoist.com) API
with a token you supply.

## Build & test

```bash
dotnet build Termyn.slnx
dotnet test --solution Termyn.slnx
```

Requires the **.NET 10 SDK**. The build is framework-dependent and `win-x64`, so running it needs
the .NET 10 Desktop Runtime — nothing bundles the runtime, which keeps the download small and lets
it be patched on its own schedule.

To produce an installer or a portable zip, see [docs/packaging.md](docs/packaging.md).

### On a Mac

> **Mac support is under development.** The native Mac app connects to Todoist, shows the sidebar
> and each view's tasks as a list or a table, and keeps them in sync. Tasks can be added, edited,
> ticked off, indented, moved and dragged, with their due dates, deadlines, reminders, priorities and
> labels. It doesn't yet have descriptions and comments, search, editing in the sidebar, a menu-bar
> item or settings. `Termyn.slnx` doesn't build on a Mac, since the Windows projects target
> `net10.0-windows`; `Termyn.Mac.slnx` is the Mac's solution.

1. Install the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0) for your Mac's
   architecture (Arm64 for Apple Silicon). It goes in `/usr/local/share/dotnet`, and `dotnet` is on
   the `PATH` in terminals opened after the install, not in ones already open.
2. Build and test the portable projects through the solution filter that leaves the Windows ones
   out:

   ```bash
   dotnet test --solution Termyn.Portable.slnf
   ```

The Mac app also needs:

3. **Xcode**, the full app from the App Store rather than the Command Line Tools alone. Open it
   once to let it finish installing, then point the command-line tools at it:

   ```bash
   sudo xcode-select -s /Applications/Xcode.app/Contents/Developer
   ```

   A macOS workload names the one Xcode it was built against and refuses any other. The Mac
   projects turn that check off (`ValidateXcodeVersion`), so a newer Xcode works too.

4. **The macOS workload.** `sudo` doesn't search the `PATH` your shell has, so `dotnet` is named in
   full:

   ```bash
   sudo /usr/local/share/dotnet/dotnet workload install macos
   ```

5. Build the app and open it:

   ```bash
   dotnet build src/Termyn.App.Mac
   ```

   ```bash
   open src/Termyn.App.Mac/bin/Debug/net10.0-macos/osx-arm64/Termyn.app
   ```

   The token is kept in your login Keychain, as an item named "Termyn – Todoist API token". A
   rebuilt app counts as a new one to the Keychain, which asks once whether it may read the token,
   quoting that name; Always Allow settles it.

6. Test everything the Mac builds, which runs in a logged-in session since the Mac tests use AppKit:

   ```bash
   dotnet test --solution Termyn.Mac.slnx
   ```

   The Keychain tests add a temporary item to your default keychain and remove it again, under a
   service of their own (`net.tridian.termyn.tests`), so they never touch the app's token. They use
   fakes rather than Todoist.

CI builds and tests the portable projects on macOS and Linux as well as Windows, and builds and
tests the Mac app. A release tag packages it too.

## What it does

Tasks, with the outline Todoist has: projects and sub-projects, sections, labels, saved filters,
and the smart views. Sub-tasks nest to the four levels Todoist holds — shown, created, folded away
and remembered folded.

- **Capture** with Todoist's quick-add syntax, from the window, a global hotkey, or the tray.
- **Edit** a task's name, due date, priority, labels and reminders; complete, reopen, reorder,
  indent, delete, and undo.
- **Descriptions** in markdown, written as the account stores them and drawn as they read.
- **Comments**, with file attachments.
- **Find** by searching, by a saved filter, or through the command palette.
- **Offline first.** Every change is applied locally and queued; the sync loop reconciles in the
  background and says what it couldn't land.
- **Team workspaces.** Their projects are grouped under the workspace's name, in the folders the team
  keeps them in, and a change your role in one doesn't allow is refused before it's made. [What each
  role allows](docs/project-permissions.md).

Saved filters are evaluated locally against as much of Todoist's grammar as a task can answer on
its own. Anything outside that, such as somebody's name in `assigned to:`, is refused by name rather
than answered wrongly. The filters a team shares work the same way, and are listed under the team's
name.

## Layout

The solution is split so the native clients share everything below the UI: the Windows one, and the Mac one being built (a Linux one could do the same):

| Project | TFM | Role |
|---|---|---|
| `src/Termyn.Core` | `net10.0` | OS-agnostic domain model, sync engine, API client, platform-service interfaces |
| `src/Termyn.Presentation` | `net10.0` | UI-framework-agnostic presenters |
| `src/Termyn.Platform.Windows` | `net10.0-windows` | Windows platform services (DPAPI token store, paths) |
| `src/Termyn.App.Windows` | `net10.0-windows` | WinForms UI + composition root |
| `src/Termyn.Platform.Mac` | `net10.0-macos` | Mac platform services (Keychain token store, paths) |
| `src/Termyn.App.Mac` | `net10.0-macos` | AppKit UI + composition root (under development) |
| `tests/Termyn.TestSupport` | `net10.0` | Shared test doubles |
| `tests/Termyn.Core.Tests`, `tests/Termyn.Presentation.Tests`, `tests/Termyn.Perf.Tests` | `net10.0` | xUnit tests over the portable core |
| `tests/Termyn.Platform.Windows.Tests`, `tests/Termyn.App.Windows.Tests` | `net10.0-windows` | xUnit tests over the Windows layers |
| `tests/Termyn.Platform.Mac.Tests`, `tests/Termyn.App.Mac.Tests` | `net10.0-macos` | xUnit tests over the Mac layers |

`Core` and `Presentation` target `net10.0` (not `-windows`), so the compiler prevents any
Windows-only API leaking into the portable core.

## Background

This project came about because I had two motivations:

1. For some time, I'd found Todoist a truly excellent task manager but valued the OS-native feel of alternatives such as Abstractspoon TodoList. When working, productivity and familiarity matter more to me than aesthetics. I wanted an OS-native client for Todoist.
2. I've been a professional software engineer for almost 30 years, and am quite capable of building such an application, but I was intrigued by (and professionally obligated to explore) the new world of agentic development. What are the pitfalls? How good is the code? How does one safely delegate tasks to the agent without losing oversight of (and confidence in) the code produced? How *much* does one delegate? What *is* software engineering now? If I don't write code, what is my role? I needed a project where I could explore the process - and limits - of this.

...and so Termyn was born. Development is intentionally agent-executed, by and large, but lead and managed by a human. This isn't a prescriptive approach - code can be contributed by a human or agent, as long as it's considered and reviewed. That's the point.

## Documents

Written where a decision took long enough to be worth explaining twice.

| Document | What it covers |
|---|---|
| [docs/packaging.md](docs/packaging.md) | How the installer and the portable zip are built and released |
| [docs/release-checklist.md](docs/release-checklist.md) | What to run by hand against a release build before publishing it |
| [docs/performance.md](docs/performance.md) | The start-up and rendering budgets, and what was measured against them |
| [docs/description-editor.md](docs/description-editor.md) | How the markdown panel draws and edits the same text |
| [docs/comments-pane.md](docs/comments-pane.md) | How comments and their attachments are shown |
| [docs/project-permissions.md](docs/project-permissions.md) | What each role in a team project allows, and where it's checked |
| [docs/portable-split.md](docs/portable-split.md) | What in the Windows app belongs below the UI, and what doesn't |

## Licence

[MIT](LICENSE).
