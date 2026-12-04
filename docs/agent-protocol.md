[中文](代理协议.md) | **English**

# Agent protocol

The agent listens only on the local machine. The collaboration service calls the address left at check-in. Every request carries the header `X-Dodd-Token`, whose value is this project's passphrase. One process serves one repository, set by `DODD_AGENT_REPO`.

Every 10 seconds the agent `POST`s `/api/agent/hello` to the collaboration service, with the passphrase, the repository, its listen address, and whether the model is ready. Thirty seconds without a check-in counts as offline. While offline, the page can still edit and save documents. Understanding the project, conversation, and build-and-release are unavailable. A save goes into `data/pending.json` first. Several saves of the same document collapse into one. The next check-in syncs and commits them.

## Paths

| Method | Path | Role |
| --- | --- | --- |
| GET | `/health` | Whether it is listening, whether the repository exists, whether a model key is present |
| POST | `/sync` | Merge `readwrite` and `files` by modification time. If both sides changed, the newer one wins. The overwritten copy is saved under `.dodd-backup/` first |
| POST | `/commit` | Commit only the document named in the request. Unchanged content is not committed |
| POST | `/scan` | Read the repository and return a list. Write nothing |
| POST | `/draft` | Read the project brief and draft a list |
| POST | `/confirm` | Write documents from the confirmed list. Existing files are not overwritten |
| GET | `/history`, `/attach` | Conversation for one document |
| POST | `/chat`, `/stop`, `/reset` | Conversation, stop, and a new session when the company's own key is used |
| POST | `/say`, `/apply`, `/input` | With platform compute, the collaboration service writes the conversation, applies edits, and syncs the input draft |
| POST | `/job` | Start a build-and-release or a work summary. One project runs one task at a time |
| POST | `/job/stop` | Stop. An unfinished build does not commit. A stopped task does not deploy |
| GET | `/job`, `/log`, `/errors` | Status, the full log, and the tail of a failure |
| GET | `/gitstatus`, `/recent`, `/show` | Uncommitted marks, the latest commit subject, and the contents of one file |

The platform compute key does not enter the agent. During automatic repair the agent sends the log to `POST /api/agent/fix` on the collaboration service. The service calls the model, draws from the quota, and returns the allowed files for the agent to write.

## Release stages

The order is fixed. The log can be read while the task runs. If the process restarts, a task that was running is recorded as interrupted.

| Order | Stage | What it does |
| --- | --- | --- |
| 1 | Build | Run `steps.build`. On success the version has already been written by that command |
| 2 | Version for checked options | If an option was checked and it has its own version file, increment the last component. Unchecked options are skipped |
| 3 | Sync documents | Documents from the web are in the repository at this point |
| 4 | Commit and push | The subject is "发布：版本 x". The body records who ran it, when, and which files the model repaired. `dist/` and the download directory are not committed. A missing remote or a failed push does not stop the sequence |
| 5 | Installer | Runs only when a checked option has a package command and step 4 has pushed. Failure does not block deploy |
| 6 | Deploy | Run `steps.deploy`. If an earlier step stopped the task, deploy does not run |

When a command fails: if the output looks like a network blip, run it again unchanged. Otherwise the model makes the smallest edit inside `fixDirs` and the step runs again, up to `fixLimit` times. If it still fails, or the model says it cannot, the task stops as failed and the log says why. A repair that happens only at deploy is committed once more after deploy finishes.

A work summary uses the same task: one at a time, sharing the log and stop. With no `summary` step, the button is not shown.
