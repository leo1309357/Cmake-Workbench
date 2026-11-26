# CMake Workbench

Windows 桌面工具，用于打开 CMake 项目、匹配本机编译器、编辑本机预设，以及配置、构建和运行目标。

## 使用

1. 解压 Windows x64 自包含发布包并运行 `Workbench.Desktop.exe`。在顶部选择含 `CMakeLists.txt` 的项目目录。
2. 选择基础配置预设。打开 Eraphanis 时可以选 `msvc-debug-x64` 或 `mingw64-debug`，然后检查右侧匹配的工具链。
3. 点击「配置」「构建」。配置成功后，「运行」页会列出 CMake 报告的可执行目标，支持设置命令行参数和工作目录。
4. 用「预设编辑器」创建或保存本机预设。用项目概览里的「加载本机预设」打开已有的 Workbench 预设。
5. 工具链未被发现时，在「工具链」页导入安装目录。选择磁盘根目录并启用递归扫描可以扩大范围。可以指定 `cmake.exe` 完整路径并单独验证工具链。

### Visual Studio 和 VS Code 迁移

在新电脑打开项目后，点击「修复 Visual Studio」或「修复 VS Code」。两项操作都会重新扫描和验证工具链，生成同名的本机配置与构建预设，供两个 IDE 共用。新预设使用各自的构建目录，复制过来的缓存会保留在原位置。

在 Visual Studio 以文件夹方式打开项目，在工具栏的 CMake 配置下拉框里选择 `workbench-mingw64-debug` 等本机配置，再选择同名的构建预设。Visual Studio 修复还会检查安装目录内置的 CMake 能否读取预设，以及它是否支持生成器。

在 VS Code 命令面板运行 **CMake: Select Configure Preset**，首次选择对应的 Workbench 本机预设，例如 `workbench-mingw64-release`。需要限定构建目标时，也选择同名的 **Build Preset**。同一工作区后续重新修复时，生成的预设名称保持一致。可以在工作台日志查看因缺少匹配工具链而跳过的预设。

共享的 `CMakePresets.json` 作为继承来源。Workbench 把它管理的条目写进 `CMakeUserPresets.json`，保留已有条目。迁移时带上源码、共享预设和项目资源即可，本机预设和 `build-workbench/` 通常可以留在原机。需要保留本机预设里的自定义参数时，也可以复制本机预设，到目标机加载后重新配置。Git 用户可把本机预设和构建目录加入仓库的本地排除规则。

## 支持范围

- MSVC 通过 Visual Studio 生成器工作，按 CMake 支持的版本选择已安装的 Visual Studio 或 Build Tools 实例。
- MinGW-w64 支持 MinGW Makefiles，也可使用 Ninja。项目路径含非 ASCII 字符时优先推荐 Ninja。只有 Ninja 的 MinGW 安装也可以导入。
- GNU 目标的 Windows Clang 支持通过 Ninja 导入。构建前可用 C、C++、资源编译和链接探针验证整套工具链。
- 构建目录按项目位置、CMake、生成器和工具链分配。旧机器的 CMake 缓存会被检测到，并可通过重新配置换用新的目录。
- 项目概览提供配置/构建预设和 Git 工作区状态。Git 分支操作、迁移包和自动安装工具链留待后续版本。

## 编译和验证

需要 .NET 10 SDK。Workbench 调用本机的 CMake 和编译工具，建议 CMake 3.25 以上。Visual Studio 2026 生成器需要 CMake 4.2 或以上。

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

`tests/verify-migration.ps1` 用真实编译器验证迁移、SDK 路径继承、Make 与 Ninja 切换、缓存完整性、IDE 预设复用和程序参数传递。它也会运行核心回归测试，覆盖旧运行目标、日志缓冲和取消进程。完整测试需要 PowerShell 7、x64 MinGW-w64、Ninja 和 MSVC。只有 MinGW 工具链时可以用 `-SkipMsvc`。

```powershell
pwsh -File tests/verify-migration.ps1
dotnet publish src/Workbench.Desktop -c Release -r win-x64 --self-contained true -o artifacts/win-x64
```
