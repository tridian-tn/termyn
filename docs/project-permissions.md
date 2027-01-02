# What a project lets you do

A team workspace gives each person a role in each project, and Todoist refuses a change the role
doesn't allow. It only does that once the change is synced, and Termyn applies changes locally
first, so a refused one would sit on screen as though it had been made and then vanish. So Termyn
checks first, and refuses it before anything's changed.

`ProjectAccess` in Core works out what a project allows, from three fields on the project and one on
its workspace:

| Role | Tasks and sections | Complete | Comment | Rename project | Description | Delete project |
|---|---|---|---|---|---|---|
| `CREATOR` | yes | any | yes | yes | yes | yes |
| `ADMIN`, `READ_WRITE` | yes | any | yes | yes | yes | no |
| `EDIT_ONLY` | yes | any | yes | yes | no | no |
| `COMPLETE_ONLY` | no | assigned to you | yes | no | no | no |

- **A workspace's admins** can rename, describe and delete its projects whatever their role in each.
- **`is_frozen`** marks a project left over from a cancelled plan. It can be looked at and deleted,
  and nothing else: no reminders on its tasks either. The account's own projects can be frozen too.
- **`can_comment: false`** takes comments away whatever the role.
- **Somebody else's comment** can't be edited or deleted, or have its file taken off, whatever the
  role. Todoist's help page says only the person who posted a comment can delete it. It doesn't
  mention editing, which is refused here as well. This is the one rule that refuses when Termyn
  can't tell: see [comments-pane.md](comments-pane.md).
- **Setting reminders** is open to every role, so only a frozen project refuses it.
- **Renaming a team's folder** isn't refused, since Todoist doesn't say which roles may. If it turns
  one down, the old name comes back.
- **Starring a project** is about the account's own list, so it's never refused.

**Anything Todoist hasn't said is allowed**, and so is a role Termyn doesn't know. Allowing too much
leaves the change for Todoist to refuse, as before. Allowing too little would stop someone doing what
they're entitled to, with no way round it.

## Where the roles came from

Todoist's documentation names the five roles but doesn't say what each allows. The table is from the
`role_actions` list Todoist syncs. That list has five entries, but the last three are all named
`READ_WRITE`, so Termyn can't look a role up in it and the table is written out in code instead. Which
of the three is which was taken from their order, which matches the documented order of the roles, and
from what's in them: the last has no way of changing a task. `EDIT_ONLY` and `COMPLETE_ONLY` haven't
been tried against a live project.

## Where it's checked

- **The engine** checks in `Persist`, which every write goes through, and throws
  `NotPermittedException` with the reason. The sync sending something again isn't checked.
- **Menus and the palette** grey what isn't allowed, through `TaskAbilities.Allowed` and
  `Commands.Needs`. Over several tasks, every one has to allow it.
- **A key that skips the menu** says why on the status bar (the subtitle on a Mac), before opening
  anything that asks for more.
- **Drags and the move picker** leave out projects that can't be added to.
- **A capture** into one is handed back with the reason, and the words still in the box.

## When a role is lowered

A sync can bring a lower role while something's half done:

- **An undo or a redo** takes back what it still can. It says why the rest was left, and lets go of it,
  so it doesn't block the ones before it.
- **A description being typed** stays in the box, unsaved, with the reason on the status bar. It's kept
  for that task when the selection moves on, and written if the role comes back. Closing Termyn lets go
  of it.
- **A file being uploaded** for a comment that's no longer allowed is deleted again.
