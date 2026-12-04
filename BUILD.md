[中文](编译说明.md) | **English**

# Build the DODD agent

Source: <https://github.com/andrewsty/dodd-agent>

Install the .NET 10 SDK. Run the command below from the repository root after cloning, or enter `dodd-agent-src` after unpacking the zip. The two trees match. Pick the command for this machine.

The first build for a given system needs access to NuGet so the runtime for that system can be prepared. The output is a single program. The target machine does not need a separate runtime installed.

## Linux

```
dotnet publish agent/Dodd.Agent/Dodd.Agent.csproj -c Release -r linux-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o dist/linux-x64
```

The program is `dist/linux-x64/dodd-agent`.

## Windows

```
dotnet publish agent/Dodd.Agent/Dodd.Agent.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o dist/win-x64
```

The program is `dist/win-x64/dodd-agent.exe`.

## Mac (Apple silicon)

```
dotnet publish agent/Dodd.Agent/Dodd.Agent.csproj -c Release -r osx-arm64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o dist/osx-arm64
```

The program is `dist/osx-arm64/dodd-agent`.

## Mac (Intel)

```
dotnet publish agent/Dodd.Agent/Dodd.Agent.csproj -c Release -r osx-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o dist/osx-x64
```

The program is `dist/osx-x64/dodd-agent`.

## Start

Put the `dodd-agent.env` from project management in the same directory as the program. On Linux and Mac, run the program from that directory. On Windows, run `dodd-agent.exe`. If Linux or Mac says it cannot be executed, run `chmod +x` first. Environment variables already set override the same names in the file. One project uses its own process.

What the agent does, and which problems document-driven development addresses, is in the [README](README.en.md).
