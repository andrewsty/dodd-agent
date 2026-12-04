[中文](代理协议.md) | **English**

# Agent protocol (version 2)

The agent on the developer machine **connects out to the collaboration service**. The service never connects to the developer machine. The machine can sit on an internal network or behind NAT, with no open port and no call-back address (the old `DODD_AGENT_URL` is gone).

One agent process serves one repository. Settings go in `dodd-agent.env` or the environment:

| Variable | Role |
| --- | --- |
| `DODD_SERVER_URL` | Address of the collaboration service |
| `DODD_AGENT_TOKEN` | This project's agent token, copied from the project settings page. It is replaced when the project is archived |
| `DODD_AGENT_REPO` | Repository directory on this machine |
| `DODD_AI_PROVIDER`, `DODD_AI_COMPUTE`, `DODD_AI_BASE_URL` | Which model to use. `platform` means platform compute: the key never reaches the developer machine |

A version 1 agent cannot talk to a version 2 service (check-in returns 426). Upgrade it.

## Connection

| Method | Service path | Role |
| --- | --- | --- |
| POST | `/api/agent/hello` | Check-in every 15 seconds: token, `protocol: 2`, repository, whether the open directories exist, whether the model is ready, and a summary of `dodd.release.json` (whether release and work summary exist, option titles; never the commands). Unknown token 404, archived project 410, agent too old 426 |
| POST | `/api/agent/poll` | Long poll for work, up to 25 seconds, at most 16 calls at a time. With no check-in or poll for 45 seconds the agent counts as offline |
| POST | `/api/agent/reply` | Return the result of one call: `id`, HTTP status, body |
| POST | `/api/agent/model` | With platform compute the agent calls the model through here. The service reserves an estimate from the quota, settles on actual usage, and releases the hold on failure or cancellation. Returns `text`, `input`, `output`, `model`, `truncated` |

Each call is `{id, method, path, body}`. The agent forwards it to its own local interface, which listens only on `127.0.0.1` on a random port and requires an `X-Dodd-Local` header carrying a key generated at each start, so other programs on the machine cannot call in. Then it returns the result. The service sets a time limit on every call (usually 20 to 30 seconds, up to 3 minutes for file transfer) and answers 504 when it runs out. Long work (understanding the project, conversation, build) is started in the agent and then polled.

## Local interface

| Method | Path | Role |
| --- | --- | --- |
| GET | `/health` | Whether the repository exists and the model is ready |
| POST | `/sync/state` | Hash and size of every file in the open directories |
| POST | `/sync/get`, `/sync/put` | Fetch files; write and delete files. Overwritten files are backed up to `.dodd-backup/` first |
| POST | `/commit` | Commit only the given documents, credited to the person who saved them on the web. No change, no commit |
| POST | `/understand` | Read the whole repository in batches; the model groups it into **one document per business requirement** |
| POST | `/draft` | For a project starting from scratch, draft the requirement list from a one-line description |
| GET | `/scan/result` | Result of the two above |
| POST | `/confirm` | Write the ticked documents. Existing files are never overwritten |
| GET | `/history` | Conversation for one document, kept in `.dodd/chat.json` |
| POST | `/chat`, `/stop`, `/reset`, `/input` | Converse, stop, new session, share the input draft |
| GET, POST | `/turn`, `/undo` | Which files a turn changed, before and after; undo that turn |
| GET, PUT | `/release-config` | Read or change `dodd.release.json`. A change is committed |
| POST | `/job`, `/job/stop` | Start build-and-release or a work summary; stop it. One at a time per project |
| GET | `/job`, `/log`, `/errors`, `/releases` | State, full log, tail on failure, release records (`.dodd/releases`) |
| GET, POST | `/browse`, `/dirs`, `/mkdir` | Browse developer-machine directories in the new-project wizard |

## Three-way sync

Every 20 seconds, and right after a web save or a finished conversation, the service syncs the open directories:

1. It compares the agent's hashes, its own hashes, and the baseline from the last sync (`data/sync/<project>.json`).
2. Changed on one side only: take that side. Changed on both: **the service wins**, and the developer machine's copy is kept as "name (开发机冲突 MMdd-HHmm).md". Nothing is lost.
3. Deleted on one side and unchanged on the other: delete on both.
4. Web saves not yet committed are handed to `/commit` one by one, credited to whoever saved. While the agent is offline they wait in `data/pending.json`.

The first sync has no baseline, so every file that differs between the two sides gets a conflict copy. Look and delete the extra one.

## How conversation changes code

The model first names the files it wants with `dodd-read`, and the agent gives it their content. Then it proposes replacements with `dodd-edit` ("old text → new text"). The old text must occur **exactly once** in the file, unread files cannot be changed, and only directories allowed in the project settings can be written (business users only `docs/业务`). The content before each turn is saved in `.dodd/undo`, so the web page can show the change and undo it.

## Build and release

Commands live only in `dodd.release.json` at the repository root and are committed with the code. The web page can pick only options from that file and can never add commands. An admin can edit the file on the web; the change is recorded as a commit.

```json
{
  "versionFile": "VERSION",
  "fixDirs": ["src"],
  "fixLimit": 2,
  "build": ["./build.sh"],
  "deploy": ["./deploy.sh"],
  "commit": ["src", "tests", "README.md"],
  "options": [{ "id": "installer", "title": "制作安装包", "package": ["./package.sh"] }],
  "summary": [["./summary.sh"]]
}
```

The order is fixed and the log can be read live. When the process restarts, a running job is recorded as interrupted.

| Order | Stage | What it does |
| --- | --- | --- |
| 1 | Sync documents | The service syncs first; release is refused while someone has unsaved changes |
| 2 | Build | Runs `build`. On success the version is already written by that command |
| 3 | Version per option | Bumps the last digit only for ticked options that have their own version file |
| 4 | Commit and push | **Commits only** what `commit` lists, plus the document directories, the AI-writable directories and the version file. Secret files and `.dodd` never go in. The message is "发布：版本 x", the body names the operator, the time and the files the AI fixed. Continues without a remote or when push fails |
| 5 | Installer | Only for ticked options with a package command, and only if step 4 pushed. Failure does not block deploy |
| 6 | Deploy | Runs `deploy`. Skipped if anything before was stopped |

When a step fails: if the output looks like a network hiccup, it reruns once as is; otherwise the model makes the smallest change inside `fixDirs` and reruns, at most `fixLimit` times. If it still fails, the job stops as failed and the log says why. Every release (succeeded, failed or stopped) writes a release record.

Who may release: company admins, and members ticked "can release". Read-only members cannot.

Work summary uses the same job machinery: one at a time, shared log and stop. Without `summary` the button is hidden.
