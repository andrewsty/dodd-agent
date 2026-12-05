**中文** | [English](README.en.md)

# DODD 开发机代理：文档驱动开发（Document-Driven Development）

DODD 是文档驱动开发。名字里的 O 来自 Document，用来和领域驱动设计的 DDD 分开。这个仓库是 DODD 的开发机代理，单独开源。它装在有仓库和编译环境的那台机器上：读需求文档，按文档改代码，提交，再按项目自己的命令编译和发布。仓库、模型密钥和编译器留在这台机器上。

**DODD agent** is the open-source local agent for **document-driven development**. Requirements stay in Markdown. The agent edits the git repository on the developer machine, commits one document at a time, then builds and deploys with the project's own commands. Source code and API keys do not have to leave that machine.

协作服务地址：[dodd.botai.top](http://dodd.botai.top/)。公司管理员在登录后的「代理下载」里可以拿各系统安装包，也可以克隆本仓库自己编译。

协作服务放在合规的环境里。开发者和业务专家在上面协作研发的同时，可以解决 Claude 和 Codex 在部分区域不可用的问题。用平台算力时，模型调用从这台服务发出。

## 这个代理做什么

一个正在运行的代理只对一个项目。环境变量 `DODD_AGENT_REPO` 指到那个项目的仓库，`DODD_AGENT_TOKEN` 是这个项目的口令，`DODD_SERVER_URL` 指向协作服务。一家公司有多个项目，就起多个进程。

代理主动连协作服务：报到、长轮询取活、交回结果。协作服务从不连开发机，所以开发机可以在内网或 NAT 后面，不用开端口。代理自己的接口只听 `127.0.0.1` 的随机端口，还要带一把每次启动随机生成的钥匙。它在这台机器上做这些事：

- 每 15 秒向协作服务报到，带上仓库、模型是否就绪、网页上开放的目录在不在、`dodd.release.json` 里有哪些发布选项（不带命令）。45 秒既没报到也没取活就当成离线。
- 把可编辑的文档和附件与开发机仓库按内容哈希三方同步。只有一边改了就拷过去；两边都改了以网页上的为准，开发机那份另存成「原名（开发机冲突 MMdd-HHmm）.md」，谁都不丢。被覆盖的内容先备份到 `.dodd-backup/`。
- 保存一篇文档之后，只提交这一篇。作者是保存人。内容没变不提交，也不带上仓库里的其他改动。
- 读整个已有仓库，由模型归纳出业务需求，一个业务需求一篇文档（不是一个代码文件一篇），等人确认后再写。已经有人写过的文档不覆盖。没配模型时直接说明，不硬猜。
- 空仓库从一篇项目说明起草需求清单，确认后生成一篇篇文档。
- 按文档和允许改的目录调用模型，先读文件再按「原文 → 新文」精确替换，每一轮都能在网页上看改动、撤销。模型可以是 Claude、Codex、Cursor、GitHub Models，或一家 OpenAI 兼容接口。
- 跑编译发布或工作总结。命令只写在仓库根的 `dodd.release.json` 里，网页不能临时塞命令。同一项目同时只跑一个任务，日志可以实时看，也可以停止，每次发布留一条记录。

路径和发布阶段见 [docs/代理协议.md](docs/代理协议.md)。

## 代理解决的问题

把 AI 接进现有研发，通常会卡在四件事上。这个代理就是为这四件事做的。

**仓库和密钥要留在开发机。** 代码、依赖、编译器和部署入口已经在某台机器上。把整仓交给外面的运行环境，密钥和构建脚本会跟着出去，内网机器也连不上。代理把进程放在那台机器上，只对外露出本机地址和一把项目口令。用本公司密钥时，密钥写在开发机的 `dodd-agent.env` 里，报到时只告诉协作服务「密钥在不在」，不上传密钥。用平台算力时，开发机不放模型密钥，协作服务自己调用并按公司额度扣 token。GitHub 仓库的远程地址同样留在这台机器上，用 `gh auth login` 或 SSH。GitHub 不走平台算力。

**网页上的文档要能写回真实仓库。** 人在协作服务上改的是一份副本。代理离线时，页面仍能保存，改动先记在服务上；代理再次报到后补同步、补提交。这样业务专家不用登录开发机，仓库里仍然留下这一篇的 git 历史。

**AI 只能改事先点名的目录。** 对话里能写的目录、发布失败时允许修复的目录，都由项目事先选定。不选代码目录，就只能聊天，不能改文件。自动修复只读这一步的日志，只做让当前命令通过的最小修改，改完重跑这一步。一个任务默认最多自动修几次，由工作区配置，设为 0 就关闭。网络抖动不改代码，直接重跑。

**编译和发布仍用这家公司自己的命令。** 代理不实现编译器、安装包格式和部署脚本。它按固定顺序调度：编译、按勾选改版本、把文档同步回仓库、提交并推送、按勾选打包、部署。日志回到页面。编译失败或中途停止不提交。推送失败时部署仍会进行，日志写明原因。

## DODD 开发模式

一条需求就是文档目录里的一篇 Markdown。改需求就是改这篇文档。保存之后，这篇文档是 AI 改代码的依据，也是这一版发布所依据的内容。看懂现有系统、一起改需求、让 AI 改代码、把版本交出去，都走这条链。

```
业务专家、研发  --写文档-->  协作服务  --口令-->  开发机代理  -->  本机仓库
                                              编译、提交、推送、部署
```

需求按读者分成两类，生成的时候就分开：

| 读者 | 放在 | 谁能看见 |
| --- | --- | --- |
| 业务专家 | `业务/` | 业务专家和研发都能看、能改 |
| 研发 | `研发/` | 只有研发能看、能改 |

业务专家看不到研发需求。搜索、目录和直接打开路径都一样。仓库里原来的 README、注释和旧文档只作为阅读材料。理解项目不改它们，也不把它们直接当成协作文档。

### 已有项目

仓库里已经有代码、文档目录还是空的时候，点「理解项目」：

1. 代理只读仓库：目录结构、程序入口、已有说明、需求类文件、接口和测试。这一步不改代码，不写文件。
2. 页面给出一份清单。每条现有需求一行：读者是业务还是研发、建议的文档路径、一句话说明现在做什么、对应的代码位置、依据是读了哪些文件。人能确认的行为归业务，路径落在 `业务/`。做法、协议、构建、数据表和测试归研发，路径落在 `研发/`。
3. 人决定保留、合并、拆开、丢掉或改名。没确认之前不写文件。
4. 确认后写入文档目录。每篇写下现在的行为，并记下代码位置，作为以后修改的基线。
5. 之后的迭代只改这些文档。AI 按文档里的代码位置去找实现。

同一仓库可以再跑一次，用来补还没有文档的需求。已经写过的文档不覆盖。

### 从零开始

仓库是空的，或者只有编译和部署命令。不跑「理解项目」。

1. 先写一篇项目说明：做什么、给谁用。保存。
2. 从这篇说明起草需求清单，仍要人确认。
3. 确认后生成一篇篇文档。每篇先只有标题和三个小节：做什么、不做什么、怎样算完成。
4. 人把文档写具体。文档还没写清楚时，AI 不生成业务代码。
5. 写清楚之后，AI 按文档在允许改的目录里写代码，再走编译发布。

也可以自己新建第一篇，不走起草。有了文档目录之后，和已有项目是同一套编辑、AI 和发布。

### 发布

点「编译发布」先勾选这一版要做的选项，例如制作安装包，可以多选，也可以都不选。确定后按这个顺序进行。同一时间只跑一个任务，可以停止。

| 顺序 | 阶段 | 做的事 |
| --- | --- | --- |
| 1 | 编译 | 跑项目的编译命令。成功后版本号已经由这条命令写好 |
| 2 | 按选项改版本 | 勾了、并且选项有自己的版本文件，才把版本加上。没勾的跳过 |
| 3 | 同步文档 | 网页上保存过的文档此时写回仓库 |
| 4 | 提交并推送 | 说明是「发布：版本 x」。正文写操作人、时间和 AI 修过的文件。编译产物不进提交 |
| 5 | 安装包 | 只在勾了带打包命令的选项、并且第 4 步已经推送成功时跑 |
| 6 | 部署 | 跑项目的部署命令。前面如果停了，就不部署 |

没有编译命令的项目不显示「编译发布」。代理离线时，理解项目、对话和发布不可用，编辑和保存仍可用。

## 这种模式解决什么问题

**需求和实现各写各的。** 聊天记录、工单和仓库说明会各说一版。DODD 把现行需求收成文档目录里的独立篇章。历史留在这一篇上：谁改的、和上一版差在哪，都能看。AI 改代码时以这篇为准，按文档里记下的代码位置去找实现。

**业务专家进不了研发循环。** 懂业务的人不必去看分支、编译脚本和部署步骤。页面上留下写文档、看谁改了什么、让 AI 按文档改代码、点编译发布。系统现在做什么，写在人能读的文档里，而不是散在代码注释里。

**看懂一套旧系统要靠人口述。** 已有仓库可以先只读扫描，再由人确认清单，写成业务文档和研发文档。确认前不落文件。下一次理解只补还没有文档的需求。

**新项目一上来就让模型自由发挥。** 从零开始先有项目说明，再有「做什么、不做什么、怎样算完成」。文档写清楚之前，不生成业务代码。

**一次发布里，文档、版本和部署对不上。** 发布把同步文档、提交、打包和部署收成同一次任务。提交说明写操作人和 AI 修过的文件。一次提交对应一个版本。

**多家公司、多个项目挤在同一个进程里。** 每个项目有自己的仓库、口令和代理进程。一个项目同时只跑一个任务，别的项目照常跑。人的账号由本公司管理员维护，不由代理维护。

## 获取源码

```bash
git clone https://github.com/andrewsty/dodd-agent.git
cd dodd-agent
```

协作服务上的「下载源码压缩包」是同一套目录，解开后的文件夹叫 `dodd-agent-src`。下面的编译命令在克隆下来的仓库根和压缩包里相同。

本仓库包含两块，合在一起才能编译：

| 目录 | 作用 |
| --- | --- |
| `agent/Dodd.Agent` | 开发机进程。监听本机，向协作服务报到，处理同步、对话和发布 |
| `src/Dodd.Work` | 代理用到的仓库操作：扫描、起草、同步、单篇提交、模型调用、发布阶段 |

## 自己编译

需要 [.NET 10 SDK](https://dotnet.microsoft.com/download)。第一次为某个系统编译时要能访问 NuGet，用来准备该系统的运行时。产物是单个程序，不依赖目标机器另外安装运行时。

Linux，产物 `dist/linux-x64/dodd-agent`：

```bash
dotnet publish agent/Dodd.Agent/Dodd.Agent.csproj -c Release -r linux-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o dist/linux-x64
```

Windows，产物 `dist/win-x64/dodd-agent.exe`：

```bash
dotnet publish agent/Dodd.Agent/Dodd.Agent.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o dist/win-x64
```

Mac（Apple 芯片），产物 `dist/osx-arm64/dodd-agent`：

```bash
dotnet publish agent/Dodd.Agent/Dodd.Agent.csproj -c Release -r osx-arm64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o dist/osx-arm64
```

Mac（Intel），产物 `dist/osx-x64/dodd-agent`：

```bash
dotnet publish agent/Dodd.Agent/Dodd.Agent.csproj -c Release -r osx-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o dist/osx-x64
```

更短的对照见 [编译说明.md](编译说明.md)。

## 启动

把项目管理里给出的 `dodd-agent.env` 放在程序同一目录，或用 `DODD_AGENT_CONFIG` 指到它。已经设置的环境变量盖过文件里的同名项。Linux、Mac 在该目录执行程序；Windows 执行 `dodd-agent.exe`。若提示无法执行，先 `chmod +x`。一个项目单独起一个进程。

文件里常见的项：

| 变量 | 作用 |
| --- | --- |
| `DODD_SERVER_URL` | 协作服务地址 |
| `DODD_AGENT_TOKEN` | 这个项目的口令 |
| `DODD_AGENT_REPO` | 开发机上的仓库根。可以先空着，代理报到后由协作服务写下 |
| `DODD_AI_PROVIDER` | `claude`、`codex`、`cursor`、`github` 或 `openai` |
| `DODD_AI_COMPUTE` | `own` 用本公司密钥，`platform` 用平台算力 |
| `DODD_AI_BASE_URL` | OpenAI 兼容接口的基地址 |
| `ANTHROPIC_API_KEY` | Claude，仅在本公司密钥时写在开发机 |
| `OPENAI_API_KEY` | Codex |
| `CURSOR_API_KEY` | Cursor |
| `GITHUB_TOKEN` | GitHub Models。也可以先 `gh auth login` |
| `DODD_AI_KEY` | OpenAI 兼容接口的密钥 |

网页上的开放目录是仓库根下的相对路径。代理用 `DODD_AGENT_REPO` 加上这条路径，找到开发机上的真实目录，并在报到时回报这个目录在不在。

## 许可

[MIT](LICENSE)。可以阅读、编译、修改和再分发这个代理。协作服务、公司账号和项目数据不在本仓库里。

## 检索

下面这些说法指的是同一个东西，方便按词找到本仓库：

文档驱动开发，Document-Driven Development，DODD，DODD agent，开发机代理，本地 AI 编程代理，local coding agent，self-hosted AI coding agent，需求文档驱动开发，Markdown 需求，业务专家写需求，AI 按文档改代码，理解已有项目，从项目说明起草，开发机仓库，单篇 git 提交，编译发布代理，document driven development agent，requirements to code，local git agent，AI agent on the developer machine。
