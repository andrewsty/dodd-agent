[中文](README.md) | **English**

# DODD agent: Document-Driven Development

DODD is Document-Driven Development. The O comes from Document, so the name stays distinct from domain-driven design (DDD). This repository is the DODD agent that runs on a developer machine, published on its own. It reads requirement documents, edits code from those documents, commits, then builds and deploys with the project's own commands. The repository, model keys, and compiler stay on that machine.

Requirements stay in Markdown. The agent edits the git repository locally, commits one document at a time, then builds and deploys. Source code and API keys do not have to leave the machine.

Collaboration service: [dodd.botai.top](http://dodd.botai.top/). After a company administrator signs in, Agent download offers a build for each system, or this repository to compile locally.

The collaboration service runs in a compliant environment. Developers and business specialists work together there, and Claude and Codex stay usable from regions where those services are not directly available. With platform compute, the model call goes out from this service.

## What the agent does

One running agent serves one project. `DODD_AGENT_REPO` points at that project's repository, `DODD_AGENT_TOKEN` is the project passphrase, and `DODD_SERVER_URL` is the collaboration service. A company with several projects starts several processes.

The agent connects out to the collaboration service: it checks in, long-polls for work and returns results. The service never connects to the developer machine, so the machine can sit on an internal network or behind NAT with no open port. The agent's own interface listens only on a random `127.0.0.1` port and requires a key generated at each start. On that machine the agent:

- Checks in every 15 seconds with the repository, whether the model is ready, whether each published directory exists, and which release options `dodd.release.json` offers (never the commands). Forty-five seconds without a check-in or poll counts as offline.
- Syncs editable documents and attachments three ways by content hash. A change on only one side is copied across. If both sides changed, the web copy wins and the developer machine's copy is kept as "name (开发机冲突 MMdd-HHmm).md", so nothing is lost. Overwritten content is saved under `.dodd-backup/` first.
- After a document is saved, commits that document only. The author is the person who saved it. Unchanged content is not committed, and other edits in the repository are left out of the commit.
- Reads the whole existing repository and has the model group it into business requirements: one document per business requirement, not one per code file. Documents are written only after a person confirms the list, and ones already written are left in place. With no model configured it says so instead of guessing.
- For an empty repository, drafts a requirement list from a project brief, then writes one document per confirmed item.
- Calls a model from the document and the directories the project allows. The model reads files first and then makes exact "old text → new text" replacements; every turn can be reviewed and undone on the web. The model can be Claude, Codex, Cursor, GitHub Models, or an OpenAI-compatible endpoint.
- Runs a build-and-release or a work summary. The commands live only in `dodd.release.json` at the repository root; the web page cannot add any. One project runs one task at a time. The log can be read while it runs, the task can be stopped, and every release leaves a record.

Paths and release stages are in [docs/agent-protocol.md](docs/agent-protocol.md).

## Problems the agent is for

Putting AI into an existing engineering setup usually stalls on four points. The agent is built for those four.

**The repository and the keys stay on the developer machine.** The code, dependencies, compiler, and deploy entry already live on one machine. Handing the whole repository to an outside runner takes the keys and build scripts with it, and a machine on a private network cannot be reached that way. The agent runs on that machine and exposes only a local address plus one project passphrase. With the company's own key, the key is written in `dodd-agent.env` on the developer machine. Check-in tells the collaboration service only whether the key is present. It does not upload the key. With platform compute, the developer machine holds no model key. The collaboration service calls the model and draws tokens from the company's quota. The GitHub remote stays on this machine too, via `gh auth login` or SSH. GitHub does not use platform compute.

**Documents edited on the web have to land in the real repository.** People edit a copy on the collaboration service. While the agent is offline the page can still save, and the change is stored on the service. The next check-in syncs it and commits it. A business specialist does not sign in to the developer machine, and the repository still keeps a git history for that document.

**The model may change only directories named in advance.** Directories the conversation may write, and directories a failed release may repair, are chosen on the project beforehand. With no code directory selected, the model can chat and cannot change files. Automatic repair reads the log of the current step, makes the smallest edit that lets the command pass, and runs that step again. A task has a configured repair limit. Zero turns repair off. A network blip retries the command and does not change code.

**Build and release keep the company's own commands.** The agent does not implement the compiler, the package format, or the deploy script. It runs a fixed sequence: build, bump the version for the options that were checked, sync documents back into the repository, commit and push, package the checked options, then deploy. The log returns to the page. A failed build or a stop midway does not commit. If the push fails, deploy still runs and the log says why.

## The DODD way of working

One requirement is one Markdown file in the document directory. Changing the requirement means editing that file. After it is saved, the file is what the model uses to change code, and what this release is based on. Understanding a system that already exists, editing requirements together, letting the model change code, and shipping the version all sit on that chain.

```
business and engineering  --write docs-->  collaboration service  --passphrase-->  agent  -->  local repository
                                                                                   build, commit, push, deploy
```

Requirements are split by reader when they are created:

| Reader | Path | Who can see it |
| --- | --- | --- |
| Business specialist | `业务/` | Business and engineering can read and edit |
| Engineering | `研发/` | Only engineering can read and edit |

A business specialist does not see engineering requirements. Search, the tree, and opening a path directly follow the same rule. An existing README, comments, and older documents in the repository are reading material. Understanding the project does not change them and does not treat them as the collaboration documents.

### A project that already has code

When the repository already has code and the document directory is empty, choose Understand project:

1. The agent reads the repository: layout, entry points, existing notes, requirement-like files, interfaces, and tests. This step does not change code and does not write files.
2. The page shows a list. Each current requirement is one row: business or engineering reader, a suggested path, one sentence on what it does now, where the code is, and which files that reading used. Behavior a person can confirm is business, under `业务/`. Approach, protocol, build, tables, and tests are engineering, under `研发/`.
3. A person keeps, merges, splits, drops, or renames each row. Nothing is written before that confirmation.
4. Confirmed rows are written into the document directory. Each file records the current behavior and the code location, as the baseline for later changes.
5. Later iterations edit these documents. The model follows the code locations written in them.

The same repository can be read again to fill in requirements that still have no document. Documents already written are not overwritten.

### Starting from nothing

The repository is empty, or it only has build and deploy commands. Understand project is not used.

1. Write a project brief: what it does and who it is for. Save it.
2. Draft a requirement list from that brief. A person still confirms it.
3. Confirmed items become documents. Each one starts with a title and three sections: what it does, what it does not do, and what counts as done.
4. People fill the documents in. Until a document is specific, the model does not generate business code.
5. Once it is specific, the model writes code in the allowed directories, then the release runs.

The first document can also be created directly, without a draft. After the document directory exists, editing, the model, and release are the same as for a project that already had code.

### Release

Build and release first asks which options this version should include, such as making an installer. Any number can be checked, including none. The sequence below then runs. One task runs at a time, and it can be stopped.

| Order | Stage | What it does |
| --- | --- | --- |
| 1 | Build | Runs the project's build command. On success the version has already been written by that command |
| 2 | Version for checked options | If an option was checked and it has its own version file, the version is incremented. Unchecked options are skipped |
| 3 | Sync documents | Documents saved on the web are written back into the repository |
| 4 | Commit and push | The subject is "发布：版本 x". The body records who ran it, when, and which files the model repaired. Build output is not committed |
| 5 | Installer | Runs only when a checked option has a package command and step 4 has pushed |
| 6 | Deploy | Runs the project's deploy command. If an earlier step stopped the task, deploy does not run |

A project with no build command does not show Build and release. While the agent is offline, understanding the project, conversation, and release are unavailable. Editing and saving still work.

## Problems this way of working is for

**The requirement and the implementation each tell a different story.** Chat, tickets, and the repository notes each describe another version. DODD keeps the current requirement as separate files in the document directory. The history stays on that file: who changed it, and how it differs from the previous version. The model follows that file and the code locations written in it.

**Business specialists stay outside the engineering loop.** Someone who knows the business does not have to work from branches, build scripts, and deploy steps. The page leaves four actions: write the document, see who changed what, let the model change code from the document, and run the release. What the system does now is written in a document a person can read.

**Understanding an old system depends on someone narrating it.** An existing repository can be scanned read-only. A person confirms the list, and it becomes business documents and engineering documents. Nothing is written before confirmation. The next pass only fills requirements that still have no document.

**A new project starts by letting the model invent the product.** Starting from nothing begins with a project brief, then with what it does, what it does not do, and what counts as done. Business code is not generated until the document is specific.

**One release leaves the document, the version, and the deploy out of step.** Release makes sync, commit, package, and deploy one task. The commit message records the operator and the files the model repaired. One commit corresponds to one version.

**Several companies and projects share one process.** Each project has its own repository, passphrase, and agent process. One project runs one task at a time. Other projects keep running. People are managed by the company administrator, not by the agent.

## Get the source

```bash
git clone https://github.com/andrewsty/dodd-agent.git
cd dodd-agent
```

The source zip on the collaboration service is the same tree. After it is unpacked, the folder is `dodd-agent-src`. The build commands below are the same at the clone root and inside the zip.

Two parts are required to build:

| Path | Role |
| --- | --- |
| `agent/Dodd.Agent` | The process on the developer machine. It listens locally, checks in, and handles sync, conversation, and release |
| `src/Dodd.Work` | Repository work the agent uses: scan, draft, sync, one-document commit, model calls, and release stages |

## Build it yourself

Install the [.NET 10 SDK](https://dotnet.microsoft.com/download). The first build for a given system needs access to NuGet so the runtime for that system can be prepared. The output is a single program. The target machine does not need a separate runtime installed.

Linux, output `dist/linux-x64/dodd-agent`:

```bash
dotnet publish agent/Dodd.Agent/Dodd.Agent.csproj -c Release -r linux-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o dist/linux-x64
```

Windows, output `dist/win-x64/dodd-agent.exe`:

```bash
dotnet publish agent/Dodd.Agent/Dodd.Agent.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o dist/win-x64
```

Mac (Apple silicon), output `dist/osx-arm64/dodd-agent`:

```bash
dotnet publish agent/Dodd.Agent/Dodd.Agent.csproj -c Release -r osx-arm64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o dist/osx-arm64
```

Mac (Intel), output `dist/osx-x64/dodd-agent`:

```bash
dotnet publish agent/Dodd.Agent/Dodd.Agent.csproj -c Release -r osx-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o dist/osx-x64
```

A shorter list is in [BUILD.md](BUILD.md).

## Start

Put the `dodd-agent.env` from project management in the same directory as the program, or point `DODD_AGENT_CONFIG` at it. Environment variables already set override the same names in the file. On Linux and Mac, run the program from that directory. On Windows, run `dodd-agent.exe`. If the program cannot be executed, run `chmod +x` first. One project uses its own process.

Names you will usually set:

| Variable | Role |
| --- | --- |
| `DODD_SERVER_URL` | Collaboration service address |
| `DODD_AGENT_TOKEN` | Passphrase for this project |
| `DODD_AGENT_REPO` | Repository root on the developer machine. It can start empty. The collaboration service writes it after check-in |
| `DODD_AI_PROVIDER` | `claude`, `codex`, `cursor`, `github`, or `openai` |
| `DODD_AI_COMPUTE` | `own` for the company's key, `platform` for platform compute |
| `DODD_AI_BASE_URL` | Base URL of an OpenAI-compatible endpoint |
| `ANTHROPIC_API_KEY` | Claude. Written on the developer machine only when using the company's own key |
| `OPENAI_API_KEY` | Codex |
| `CURSOR_API_KEY` | Cursor |
| `GITHUB_TOKEN` | GitHub Models. `gh auth login` is another way to provide it |
| `DODD_AI_KEY` | Key for an OpenAI-compatible endpoint |

A directory opened on the web is a path relative to the repository root. The agent joins `DODD_AGENT_REPO` with that path, finds the real directory, and reports at check-in whether it exists.

## License

[MIT](LICENSE). You can read, build, modify, and redistribute this agent. The collaboration service, company accounts, and project data are not in this repository.

## Search terms

These names refer to the same project:

文档驱动开发, Document-Driven Development, DODD, DODD agent, 开发机代理, 本地 AI 编程代理, local coding agent, self-hosted AI coding agent, 需求文档驱动开发, Markdown requirements, 业务专家写需求, AI edits code from documents, understand an existing project, draft from a project brief, repository on the developer machine, one-document git commit, build and release agent, document driven development agent, requirements to code, local git agent, AI agent on the developer machine.
