# CMake Workbench

A Windows desktop tool for opening CMake projects, matching local compilers, editing native presets, and configuring, building, and running targets.

## Usage

1. Extract the Windows x64 self-contained release package and run `Workbench.Desktop.exe`. Select the project directory containing the `CMakeLists.txt` file at the top.
2. Choose a base configuration preset. For example, when opening Eraphanis, you might select `msvc-debug-x64` or `mingw64-debug`; then, verify the matched toolchain on the right.
3. Click "Configure" and "Build." Once configuration is successful, the "Run" page will list the executable targets reported by CMake, allowing you to specify command-line arguments and the working directory.
4. Use the "Preset Editor" to create or save native presets. You can load existing Workbench presets via the "Load Native Presets" option in the project overview.
5. If a toolchain is not detected, import its installation directory via the "Toolchains" page. You can broaden the search by selecting a disk root directory and enabling recursive scanning. Alternatively, you can provide the full path to `cmake.exe` to verify a specific toolchain.

## Migration for Visual Studio and VS Code

After opening a project on a new machine, click "Fix Visual Studio" or "Fix VS Code." Both actions will re-scan and verify your toolchains, generating native configuration and build presets that can be shared between the two IDEs. These new presets utilize their own dedicated build directories, while any existing cache files remain in their original locations.

In Visual Studio, open your project as a folder, select a native configuration (e.g., `workbench-mingw64-debug`) from the CMake configuration dropdown in the toolbar, and then select the corresponding build preset. The "Fix Visual Studio" process also verifies that the CMake instance bundled with the installation directory can correctly read these presets and supports the required generator.

In VS Code, use the Command Palette to run **CMake: Select Configure Preset** and choose the appropriate Workbench native preset (e.g., `workbench-mingw64-release`). If you need to specify a build target, select the corresponding **Build Preset** as well. When performing the "fix" operation again within the same workspace, the generated preset names will remain consistent. Presets skipped due to a missing matching toolchain can be identified in the Workbench logs.

Shared `CMakePresets.json` files serve as a source for inheritance. Workbench writes the entries it manages into `CMakeUserPresets.json` while preserving any existing entries. When migrating, you only need to transfer the source code, shared presets, and project assets; machine-specific presets and the `build-workbench/` directory can generally be left behind. If you need to retain custom parameters from your machine-specific presets, you can copy them and reconfigure them once loaded on the target machine. Git users may wish to add machine-specific presets and build directories to their repository's local exclusion rules (e.g., `.git/info/exclude`).

## Supported Environments

- **MSVC:** Operates via Visual Studio generators; selects from installed Visual Studio or Build Tools instances based on versions supported by CMake.
- **MinGW-w64:** Supports `MinGW Makefiles` as well as `Ninja`. `Ninja` is recommended if the project path contains non-ASCII characters. Installations of MinGW that include only `Ninja` can also be imported.
- **Windows Clang (GNU target):** Supported via `Ninja`. Before building, you can use probes for C, C++, resource compilation, and linking to verify the entire toolchain.
- **Build Directories:** Assigned based on project location, CMake version, generator, and toolchain. Existing CMake caches from previous environments are detected, and you can switch to a new directory by reconfiguring the project.
- **Project Overview:** Provides visibility into configuration/build presets and the status of your Git workspace. Features such as Git branch management, migration packages, and automated toolchain installation are planned for future releases.

## Compilation and Verification

Requires the .NET 10 SDK. Workbench utilizes the CMake and compilation tools installed on your local machine; CMake 3.25 or higher is recommended. The Visual Studio 2026 generator requires CMake 4.2 or later.
```powershell
dotnet build
dotnet run --project src/Workbench.Desktop -- C:\personal\Eraphanis
dotnet run --project src/Workbench.Cli -- scan
dotnet run --project src/Workbench.Cli -- repair ..
dotnet run --project src/Workbench.Cli -- repair .. --visual-studio
dotnet run --project src/Workbench.Cli -- configure .. --base mingw64-debug
dotnet run --project src/Workbench.Cli -- build ..
dotnet run --project src/Workbench.Cli -- run .. --target Eraphanis
```

`tests/verify-migration.ps1` uses a real compiler to verify migration, SDK path inheritance, switching between Make and Ninja, cache integrity, reuse of IDE presets, and the passing of program arguments. It also runs core regression tests, covering legacy execution targets, log buffering, and process cancellation. A full test run requires PowerShell 7, x64 MinGW-w64, Ninja, and MSVC. If only the MinGW toolchain is available, you can use the `-SkipMsvc` flag.

```powershell
pwsh -File tests/verify-migration.ps1
dotnet publish src/Workbench.Desktop -c Release -r win-x64 --self-contained true -o artifacts/win-x64
```
