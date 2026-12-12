# A relayed session stands where its client does

**Decision.** The directory a relay sends with each call, and names its session by, is the directory
its client's process stands in at that call, read from the process: `/proc/<id>/cwd` on Linux, and on
Windows the current directory in the process's parameters block. It is followed only where it speaks
for the session, which the relay decides once, when it starts: the client's directory then was the
relay's own, or another checkout of the same repository. Otherwise the directory the client started the
relay in names the session throughout, as before. `SessionDirectory` holds the rule; a directory that
cannot be read, or no longer exists, falls back to where the relay started.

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
another checkout of the relay's repository is the desktop case: a worktree of the project its servers
were started in. The same repository is not enough: a client in the relay's own checkout that started
the relay in another folder of it -- a test runner starting a server in a fixture -- chose that folder.
Anything else is left alone, because a wrong directory is a confident answer from the wrong
compilation, where the relay's directory is at worst one the session started in.

**Alternatives that lost.**

- *Answer a bare call from a workspace already open.* The routing invariant forbids it: what is loaded
  is a fact about what some session did earlier, not about this call. A session's own earlier calls
  would be a fact about this session, but they cannot help its first call, or a relative path, and a
  session that has moved would have its old workspace held up as the answer.
- *Follow the client's directory whatever it is.* Wrong for every editor host, as above.
- *Decide afresh at every call whether to follow.* A session that moved to an unrelated folder would
  stop being followed exactly when following matters.
- *Ask the client.* No field in the protocol carries a session's directory other than roots, and
  Claude Code sends none.

**What it costs.** Reading another process's directory on Windows reads its memory through two fixed
offsets, which every 64-bit Windows shares on x64 and ARM64 alike. A 32-bit client under WOW64 keeps
its directory in a 32-bit block, so it is not read, and neither is anything on a platform with no
`/proc` and no `ntdll`; both fall back to the relay's directory. The read is a few system calls,
made once per call, and once more to decide whether the introduction the broker holds is stale.
