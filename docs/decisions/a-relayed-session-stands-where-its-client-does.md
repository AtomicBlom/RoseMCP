# A relayed session stands where its client does

**Decision.** The directory a relay sends with each call, and names its session by, is the directory
its client's process stands in at that call, read from the process: `/proc/<id>/cwd` on Linux, and on
Windows the current directory in the process's parameters block. It is followed only where it speaks
for the session, which the relay decides once, when it starts: the client's directory then was the
relay's own, or a linked worktree of the same repository other than the checkout the relay started in.
Otherwise the directory the client started the relay in names the session throughout, as before. A
followed directory that cannot be read, or no longer exists, keeps the session where it was last read
standing, and a call measured from a directory that no longer exists is refused, saying so. `SessionDirectory` holds the rule, and
a stdio broker hosted in the same process -- with no tray, under `--no-relay`, or off Windows -- follows it too,
through `BrokerOptions.CallerDirectory`. The relay says in its log, once, whether it follows its client,
which process it found, where that stood, and why.

**The failure it prevents.** A client starts its stdio servers once, and its session can move
afterwards. Claude Code moves into a worktree it enters, and into a folder the person switches the
session to; the desktop app starts a session's servers in the project it was opened on and runs the
session in a worktree of that project. Every relative path was then measured from a checkout the
session had left, and every bare call resolved there. With six worktrees of one repository, the main
checkout's copy of a file answered in place of the worktree's, a write could land in it, and results
came back relative to it. A session that began in a scratch folder and moved to a repository was told
no solution was near the scratch folder. Nothing in the working copy the session could see showed any
of it.

**Why the client's own directory.** It is the only fact on the machine that moves with the session.
The relay's directory is fixed when it starts. Roots are the protocol's answer, but the revision Claude
Code speaks deprecates them, and it declares none. The client's process directory is where Claude Code
keeps its session: entering a worktree or switching folders moves it, and a shell's `cd` inside the
session does not, so a path the agent writes relative to its session's folder is measured from that
folder.

**Why only where it speaks for the session.** An editor that hosts MCP servers sets their directory
from its configuration, and its own process directory is wherever the editor was launched from. Following
it would send every call from the editor's install folder, or from a repository the editor happened to
be launched in rather than the one it has open. A client whose directory was the relay's at the start
is one that started the relay where it stood, so its directory is its session's. A client standing in
a linked worktree of the relay's repository is the desktop case: a worktree made for the session, of
the project its servers were started in. A linked worktree is made for a piece of work, so a process
standing in one stands there for it. It is known by its git directory's `commondir` file, which only a
linked worktree's git directory has; a `.git` file is not enough, since a submodule's checkout and a
clone made with `--separate-git-dir` have one too, and each is its repository's main checkout. A main
checkout does not speak for the session: an editor launched from one that starts its servers in a
worktree chose the worktree, and following it would send every call from the main checkout -- the
failure above, turned around. The same repository is not enough either: a client anywhere in the
checkout the relay started in, main or linked, that started the relay in another folder of it -- a test
runner starting a server in a fixture -- chose that folder. Anything else is left alone, because a
wrong directory is a confident answer from the wrong compilation, where the relay's directory is at
worst one the session started in.

**Why a directory that has gone is kept.** A worktree can be removed while a session stands in it.
Falling back to where the relay started then sends every call from the main checkout, without saying
so, and a relative write lands in the main checkout's copy of the file. Keeping the last directory sends
the calls from where the session last stood, and the broker keeps an origin that does not exist rather
than replacing it with its own directory -- which, for a broker a relay started, is the checkout the
relay started in. A call measured from it that needs a solution is refused before one is looked for,
saying the directory the session stands in does not exist, and so is a file the call would create
under it: looking would walk up from the directory that has gone to whatever solution is above it,
which for a worktree nested in its repository is the main checkout's. The refusal is the truth and
says what to do.

**Alternatives that lost.**

- *Answer a bare call from a workspace already open.* The routing invariant forbids it: what is loaded
  is a fact about what some session did earlier, not about this call. A session's own earlier calls
  would be a fact about this session, but they cannot help its first call, or a relative path, and a
  session that has moved would have its old workspace held up as the answer.
- *Follow the client's directory whatever it is.* Wrong for every editor host, as above.
- *Follow any other checkout of the relay's repository.* Wrong for an editor standing in a main
  checkout that starts its servers in a worktree, as above.
- *Fall back to where the relay started when the directory is gone.* Answers from the main checkout
  with nothing in the answer saying so, as above.
- *Decide afresh at every call whether to follow.* A session that moved to an unrelated folder would
  stop being followed exactly when following matters.
- *Ask the client.* No field in the protocol carries a session's directory other than roots, and
  Claude Code sends none.

**What it costs.** Reading another process's directory on Windows reads its memory through two fixed
offsets, which every 64-bit Windows shares on x64 and ARM64 alike; the
[security model](../debug/security-model.md) says what bounds that. A 32-bit client under WOW64 keeps
its directory in a 32-bit block, so it is not read, and neither is anything on a platform with no
`/proc` and no `ntdll`; both stay where the relay started. The read is a few system calls, made once
per call, and the same read decides whether the introduction the broker holds is stale.
