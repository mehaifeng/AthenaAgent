# Standalone Game Mode ("Athena's Polis V2")

> **必读项目记忆**：任何修改或续跑游戏模式前，请先阅读 [`Docs/PolisV2/MEMORY.md`](../../Docs/PolisV2/MEMORY.md) 与 [`Docs/PolisV2/ARCHITECTURE.md`](../../Docs/PolisV2/ARCHITECTURE.md)。

## Core Boundaries & V2 Invariants

- **Completely Decoupled from Workspaces, Conversations, and Agent Tools**: Polis is a standalone third top-level application mode (`AppMode.Polis`) mounted full-window via `Views/GameMode/PolisView.axaml` with NativeWebView airspace protection (`IsWebViewVisible`).
- **Zero Debate & Zero Intro Cutscene**: Debate (`PolisDebate*`, `debate.mjs`, `AGORA_DAIS`, `bema`) and the 30s intro cutscene (`intro.mjs`, `play-intro`, `intro-complete`) are completely removed. New saves enter live simulation immediately.
- **Strict Provider Model Gate (Reasoning-Model Safe)**: Requires both Fast (`4–24` concurrent) and Narrative models configured in `AthenaData/Game/settings.json`; neither tier sends `temperature` so reasoning models never fail with `400`.
- **Save Schema v5 & Corrupt-Save Deletion**: Up to 6 isolated slots (`AthenaData/Game/saves/<slotId>/`). Any legacy (`schemaVersion < 5`) or corrupt save is flagged `IsCorrupted = true` in the Save Lobby with a clear corruption notice and **delete-only** controls.
- **Name Limit**: All citizens, residents, guards, and archers use Chinese display names strictly `<= 4` characters with zero role prefixes.
- **Security**: Closed intent protocol (C# `PolisIntents.cs` 1:1 with JS `intents.mjs`), zero `innerHTML`/`eval` across `Assets/Polis/src/**/*.mjs`.

## Verification Commands
- `dotnet build Athena.UI.sln -c Debug`
- `ATHENA_ARCHIVE_ONLY=polis dotnet run --project Athena.Archive.Tests`
- `ATHENA_HEADLESS_ONLY=game-mode dotnet run --project Athena.UI.HeadlessTests`
- `node --test Tools/GameMode/web/test/*.test.mjs`
