# websu

[English](README.md)

Nieoficjalny, eksperymentalny port **osu!lazer** na **WebAssembly** wykorzystujący patcher IL oparty na `Mono.Cecil`. Pozwala to uruchomić całą grę bezpośrednio w przeglądarce!

> [!IMPORTANT]
> **Informacja o AI:** Przy tworzeniu tego projektu narzędzia AI były intensywnie korzystane :O

## Wymagania

- [.NET 10 SDK](https://dotnet.microsoft.com/) (C#)
- Narzędzia .NET WebAssembly (`dotnet workload install wasm-tools`)
- [Bun](https://bun.sh/) (lub Node.js / `npm`) do budowania frontendu
- Git (z obsługą submodułów) oraz PowerShell

## Kompilowanie

1. Sklonuj repozytorium razem z submodułami:
   ```powershell
   git clone --recursive <repo-url>
   ```
   Jeśli repozytorium zostało już sklonowane bez submodułów:
   ```powershell
   git submodule update --init --recursive
   ```

2. Zainstaluj workload .NET WebAssembly:
   ```powershell
   dotnet workload install wasm-tools
   ```

3. Zbuduj projekt:
   ```powershell
   .\build.ps1
   ```

   Przydatne flagi:
   - `-Publish` — publikacja z kompilacją AOT (dla konfiguracji Release)
   - `-NoAot` — wyłączenie kompilacji AOT
   - `-Configuration Debug` — budowanie w trybie Debug
   - `-RebuildInputs` — wymusza ponowne zbudowanie wejściowych bibliotek `osu.Framework` / `osu.Game`
   - `-DangerousFeatures` — odblokowuje ustawienia sieci i proxy na etapie budowania (można też ustawić zmienną środowiskową `ENABLE_DANGEROUS_FEATURES=true`)

4. Uruchom lokalny serwer:
   ```powershell
   .\start.ps1
   ```
   Domyślnie aplikacja jest dostępna pod adresem `http://localhost:5081`.

> [!IMPORTANT]
> Domyślnie `.\build.ps1` kompiluje projekt bez AOT (tryb interpretowany), co mocno obniża wydajność działania. Aby uzyskać pełnoprawną kompilację z AOT, użyj `.\build.ps1 -Publish` — pamiętaj jednak, że budowanie w tym trybie trwa znacznie dłużej i wymaga znacznie większej mocy obliczeniowej (CPU/RAM).

## Sieć

> [!CAUTION]
> Funkcje sieciowe są **domyślnie zablokowane**. Aby je odblokować, musisz zbudować projekt z flagą `-DangerousFeatures` (np. `.\build.ps1 -DangerousFeatures` lub ze zmienną środowiskową `ENABLE_DANGEROUS_FEATURES=true`).
>
> Używasz tej opcji na własne ryzyko. Autor nie ponosi żadnej odpowiedzialności za ewentualne szkody, blokady/bany konta ani inne konsekwencje wynikające z jej użycia.

## Credits

- [osu! (osu!lazer)](https://github.com/ppy/osu) — licencja MIT
- [osu!framework](https://github.com/ppy/osu-framework) — licencja MIT
- [osu!resources](https://github.com/ppy/osu-resources) — licencja Creative Commons Attribution-NonCommercial 4.0 (CC BY-NC 4.0)
- [Mono.Cecil](https://github.com/jbevain/cecil) — licencja MIT
- [naga-wasm](https://github.com/kekkon-nexus/naga-wasm) — licencja MIT / Apache-2.0
