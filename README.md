# websu

[Polski](README_PL.md)

Unofficial, experimental port of **osu!lazer** to **WebAssembly** using a `Mono.Cecil`-based IL patcher. This lets you run the entire game right in your browser!

> [!IMPORTANT]
> **AI Disclaimer:** AI tools were heavily used in the making of this project :O

## Requirements

- [.NET 10 SDK](https://dotnet.microsoft.com/) (C#)
- .NET WebAssembly build tools (`dotnet workload install wasm-tools`)
- [Bun](https://bun.sh/) (or Node.js / `npm`) for building the frontend
- Git (with submodules) and PowerShell

## Building

1. Clone the repository with submodules:
   ```powershell
   git clone --recursive <repo-url>
   ```
   If already cloned without submodules:
   ```powershell
   git submodule update --init --recursive
   ```

2. Install the .NET WebAssembly workload:
   ```powershell
   dotnet workload install wasm-tools
   ```

3. Build the project:
   ```powershell
   .\build.ps1
   ```

   Useful flags:
   - `-Publish` — publish with AOT compilation enabled (for Release)
   - `-NoAot` — disable AOT compilation
   - `-Configuration Debug` — build in Debug configuration
   - `-RebuildInputs` — force rebuilding upstream `osu.Framework` / `osu.Game` input assemblies
   - `-DangerousFeatures` — enable networking & proxy settings at build time (can also be set via `ENABLE_DANGEROUS_FEATURES=true`)

4. Start the local server:
   ```powershell
   .\start.ps1
   ```
   By default, the app is served at `http://localhost:5081`.

> [!IMPORTANT]
> By default, `.\build.ps1` builds without AOT compilation (interpreted mode), which significantly reduces runtime performance. Use `.\build.ps1 -Publish` for a full AOT-compiled build — note that this takes considerably longer and requires much more CPU/RAM to build.

## Networking

> [!CAUTION]
> Online networking is **blocked by default**. To unlock networking and proxy options, you must build the project with the `-DangerousFeatures` flag (e.g. `.\build.ps1 -DangerousFeatures` or with the `ENABLE_DANGEROUS_FEATURES=true` environment variable).
>
> Use this option at your own risk. The author is not responsible for any damages, account bans, restrictions, or other consequences resulting from its use.

## Credits

- [osu! (osu!lazer)](https://github.com/ppy/osu) — MIT License
- [osu!framework](https://github.com/ppy/osu-framework) — MIT License
- [osu!resources](https://github.com/ppy/osu-resources) — Creative Commons Attribution-NonCommercial 4.0 (CC BY-NC 4.0)
- [Mono.Cecil](https://github.com/jbevain/cecil) — MIT License
- [naga-wasm](https://github.com/kekkon-nexus/naga-wasm) — MIT / Apache-2.0 License
