# CharaLib · 角色卡册

Windows Steam 角色卡库，适配 v0.111.1、v0.114.0 和 v0.115.0。选人底栏中的「角色卡册」收录已安装模组角色、导入的 PNG 角色卡和通过 SDK 注册的角色。原版角色仍从原版入口选用。

A character album and modding SDK for Slay the Spire 2 on Windows Steam. Browse installed mod characters, collect playable PNG character cards, or register a character with private models and pools that load on selection.

## 选择发行版

- **Steam 创意工坊版**支持已安装角色、SDK 私有卡池和 PNG 预览。依照[工坊规则第 3 条](https://megacrit.com/sts2-mod-rules/)，导入只保存封面、预览和索引信息。角色模组需单独安装并启用。模组 ID 与角色类型都匹配时，卡册会自动应用封面。点「移除封面」可恢复默认外观，角色仍可选用。普通角色联机沿用游戏的模组检查。
- **GitHub 完整版**还支持在选用时载入可信 PNG 中的角色代码。只有完整版支持下文的 PNG 开局、续局和更新功能。新导出的预览支持切换初始遗物，旧卡在下一次选用后刷新缓存。
- 两版只启用一个，联机时全队使用相同发行版和版本。收藏分开保存，工坊版收藏的预览不会在切换发行版时自动获得执行权限。

The Workshop edition saves PNG covers and previews only. Enable the matching character mod separately to play. The GitHub edition can also run trusted PNG packages. Use one edition at a time and match editions across your party. Each edition has a separate collection.

## 完整版玩家

1. 从 [GitHub Releases](https://github.com/mewcodex/CharaLib/releases) 下载安装包，将其中的 `mods/CharaLib` 目录复制到游戏 `mods`，然后在游戏内启用。从 CharacterCardLib 升级时，请关闭旧版，CharaLib 会读取原收藏。
2. 有独立角色的已安装模组会自动生成 A 版封面卡，使用该模组提供的原生选人头像，并保留原有卡池与机制。只修改原版角色的模组仍从原版角色入口生效。普通模组版和同一角色的 PNG 版请择一使用。CharaLib 本身无需 BaseLib，各角色的依赖由作者指定。
3. 在选人界面点「卡册」，把原始 PNG 拖入游戏窗口，或点「导入角色卡」。点击任何角色卡都会显示详情。随包附带预览的卡可以直接查看初始遗物、基础数值和完整卡池。旧包会在首次选用时缓存详情。浏览卡片或搜索卡池时只读取预览数据。点「选用这张卡」后才会加载角色。双栏每页六张，全屏每页十二张。
4. 右上角「设置」列出提供设置的角色。普通角色模组若已登记 BaseLib 设置，可直接跳到该模组的原生设置页，返回后回到卡册。完整卡池可按名称搜索。「移出卡册」会隐藏角色，点「已移出」可浏览封面或放回。归档角色在重启后按需加载，例如继续该角色的存档，或载入依赖它的角色。同一份代码和资源重新打包成不同封面时，可重新导入切换封面。

角色 DLL 以普通模组的权限在游戏进程中运行，首次导入需要确认。分享时发送原始文件，重新编码可能丢掉角色数据。

多人新开局时在原生房间中打开卡册，选用 PNG 角色后按原版按钮准备。开局前，每位队友都需要已收藏本局使用的相同角色包及其依赖。封面和其余收藏可以不同。原版的游戏版本和普通模组检查照常运行。PNG 角色包的代码一旦载入，重新进入其他联机房间需要重启。带 PNG 角色的多人续局与中途重连暂未支持。

旧版归档记录可能没有角色 ID。首次续局会请玩家选择对应的归档角色卡，并可预览封面。确认所选角色后就会补记角色 ID，后续续局可直接恢复。

这三个版本共用一个 CharaLib 安装包，按游戏版本分别保存收藏。升级到 v0.115.0 后，请导入作者为该版本打包的角色卡。切回 v0.114.0 时可继续使用原收藏。PNG 角色卡必须匹配当前运行的游戏版本。检测到其它游戏版本时，CharaLib 会跳过补丁加载。

角色包若在载入时中断，卡册会保留收藏并显示原因。处理提示中的依赖或文件问题后，可以重新确认导入原 PNG，再选用角色。代码或资源已经部分加载时，先重启游戏再尝试。

已成功载入过的角色卡会记录角色内容的校验值。若收藏中的 PNG 丢失或损坏，可以重新导入原文件，也可以使用同一代码、资源和角色配置制作的另一版封面来修复。较早版本的收藏需先成功恢复一次，才支持用另一版封面修复。

导入同一模组 ID 的新版 PNG 时，可确认并安排更新。主菜单的「角色卡更新」会显示待安装版本和等待原因，也可在这里取消。重启后第一次在单人模式选用该角色时，会尝试更新。本机有未结束的模组存档、卡片已归档或其他进程正在使用卡库时，更新继续等待。角色 ID 需要保持一致。更新加载失败时会保留旧包，若新版代码已开始运行，请重启游戏恢复旧版。

## 两种竖版模板

发行包的 `templates` 提供 **A 封面版**和 **B 吊牌版**。A 以角色图、竖向标题和底部简要属性为主。B 以纸面信息为主，包含初始属性、遗物、卡池构成和关键词。两个示例均有 JSON、PNG 输出和排版脚本，可替换自有插图。

```powershell
python templates/render_template.py templates/cover.json MyCover.png
python templates/render_template.py templates/tag.json MyTag.png
python pack.py --manifest path/Example.json --cover MyCover.png --output Example.png --character Example.MyCharacter
```

在开发环境中，用 `File.WriteAllBytes("Example.preview.json", CharaLibApi.ExportPreview(character))` 导出已加载角色的详情。把这个文件和 `Example.json` 清单放在同一目录，打包工具会自动收录，也可用 `--preview` 指定路径。预览包含导出时的游戏语言，并且与用于联机校验的游戏内容分开。SDK 角色可以通过 `CharacterRegistration.Preview` 提供同样的只读资料。

渲染脚本使用 Python Pillow。JSON 中可更换文案、颜色、尺寸、图和字体，也可编辑脚本。自制 PNG 可跳过模板和渲染步骤。带代码角色卡总大小上限为 80 MiB，封面最长边为 4096 像素。卡册预览保留比例，原始 PNG 保留完整封面和模组内容。

打包默认面向 v0.115.0。为旧版制作角色卡时，可指定 `--game 0.111.1` 或 `--game 0.114.0`。DLL、PCK 和依赖均需使用目标游戏版本适用的构建。

## 开发者 · 延迟注册与私有卡池

常规角色模组无需接入即可出现在卡册。要按需加载角色并隔离卡池，在项目文件中引用发行包里的 `mods/CharaLib/CharaLib.dll`。将下例的 `HintPath` 改为实际路径，设置 `Private="false"`，运行时使用玩家安装的 CharaLib。

```xml
<ItemGroup>
  <Reference Include="CharaLib" HintPath="libs/CharaLib.dll" Private="false" />
</ItemGroup>
```

同时在模组清单中声明依赖。把 `min_version` 填为编译时引用的 CharaLib 版本，让游戏先加载兼容的库。

```json
{"dependencies": [{"id": "CharaLib", "min_version": "0.3.12"}]}
```

从普通 `ModInitializer` 调用：

```csharp
using CharaLib;

CharaLibApi.Register(new CharacterRegistration(
    typeof(MyCharacter),
    [typeof(MyCardPool), typeof(MyStarterCard), typeof(MyRareCard), typeof(MyPower)],
    "我的角色")
{
    Description = "选人时展示的简介。",
    Version = "1.0.0",
    Cover = () => Godot.GD.Load<Godot.Texture2D>("res://my_mod/cover.png"),
    Settings = MySettings.Build,
    OnLoaded = character => MyLocalization.Load(character)
});
```

- 声明角色独占的具体模型类型，包括专属卡池和被战斗、资源或存档引用的专属模型。角色类型会自动加入。每个模型须有公开的无参构造函数和唯一 ID。同一个类型只能归一个角色。共享模型可保留普通注册。
- 启动和浏览卡册只读预览资料。选用时才创建模型并进入原生开局流程。换角色时，该角色的专属内容退出公开模型枚举和卡池，本进程继续保留已经创建的实例。重启可按存档里的角色 ID 恢复。
- 使用自己的 `CardPoolModel`，通过 `GenerateAllCards` 或 `ModHelper.AddModelToPool` 填充。通过 `ModHelper` 添加的私有模型只允许进入同一注册项的池。作者继续实现角色的 C# 机制，并按角色给自己的全局补丁设置条件。普通模组主动改写的共享池仍由该模组管理。
- 每张 SDK 私有卡的 `CardModel.Pool` 必须返回同一角色注册项拥有的池。商店和卡牌变形会读取这个属性。需要借用无色牌或其他角色的外观时，使用 `VisualCardPool`。私有卡池仍可收录共享卡牌。
- `CharaLibApi.ApiVersion` 和 `RegisteredIds` 用于发现接口及角色。`SelectedCharacter`、`IsSelected<T>()` 用于角色条件。`GetCards<T>()` 返回可用角色的卡池快照，查询不会加载角色。
- `Cover` 与 `Settings` 可在角色加载前调用。`Settings` 接收 Godot 容器，作者自行读写配置。`OnLoaded` 在模型首次创建后调用一次，可接入本地化和角色资源。复杂场景可启用 `SynchronousRunPreload`。已适配 BaseLib 3.4.9 的场景转换接口。
- 普通模组可在初始化器调用 `CharaLibApi.RegisterSettings(typeof(MyCharacter), MySettings.Build)`，从 v0.3.6 起为已有角色添加卡册设置面板。此接口保留角色和卡池的原注册方式。面板接收 Godot 容器，作者通过自己的配置逻辑保存。若模组已有可见的 BaseLib 设置，卡册也可跳转到它。
- 同一个单角色程序集若同时发行成 SDK 模组与 PNG，请在模组初始化器内用 `if (!CharaLibApi.IsLoadingRoleCard)` 包住 `Register` 调用。PNG 导入时 CharaLib 会直接加载包内角色模型，其他必要初始化仍应执行。此属性从 CharaLib 0.3.1 开始可用。

SDK 示例通过 BaseLib 的 `PlaceholderCharacterModel` 提供测试用的角色外观。[可运行 SDK 示例](https://github.com/mewcodex/CharaLib/blob/main/checks/fixtures/PrivateRoles.cs) · [公开 API](https://github.com/mewcodex/CharaLib/blob/main/CharaLibApi.cs)

## 开发者 · PNG 打包

在同目录放置模组清单、同名 DLL 和可选 PCK。继续使用自己的 `CharacterModel`、卡池、`CardModel`、`PowerModel` 和 C# 战斗逻辑。稳定的模型 ID 和存档字段可以保持续局兼容。依赖由玩家按平常方式安装。

- `--settings-entry Example.Bootstrap.BuildSettings` 指向包内的 `static void BuildSettings(Godot.Control host)`。CharaLib 传入一个纵向容器，作者可添加 Godot 控件，通过自己的逻辑读写设置。
- `--description "角色简介"` 提供卡册详情文案。默认读取角色本地化。
- `--after-models Example.Bootstrap.RegisterAfterLoad` 指向包内无参数、非泛型的静态 `void` 方法，在模型和语言表就绪后调用。游戏在信任确认前检查程序集里的方法声明。永世沙漏用此入口补本地化。
- `--synchronous-run-preload` 为使用复杂场景的角色顺序预加载开局资源。永世沙漏已启用此选项。

### 本地适配样例

三张样卡覆盖了不同的角色机制。探针会在原生选人界面导入角色卡，从专属卡池生成战斗奖励，再用实际战斗和续局检查角色行为。

| 样卡 | 实测机制 |
| --- | --- |
| 数学家 `Mathematician` | 初始遗物生成序列，Trial Division 移除符合条件的因数并结算伤害。 |
| `ConceptGeneration` | 作者的 Harmony 补丁加载，Appointment 保持抽牌堆顺序并消耗所选卡牌上方的牌，Universe 施加自定义能力。 |
| 永世沙漏 `Aeonglass` | 战斗加载 Spine 资源，提前与延后改变待触发效果的时点，自定义牌组字段在续局后保留。 |

在三个模组均有本地构建产物的工作区，运行 `./build.ps1 -Samples` 可生成公测版样卡，输出到 `dist/cards`。永世沙漏另有同角色的 B 版封面样卡 `Aeonglass-Tag.png`。样卡使用各模组清单声明的依赖。[样卡构建脚本](https://github.com/mewcodex/CharaLib/blob/main/tools/samples.py)

## 构建

```powershell
./build.ps1 -GameDir 'D:/SteamLibrary/steamapps/common/Slay the Spire 2' -Package
dotnet build checks/CharacterCardProbe.csproj -c Release
dotnet build checks/fixtures/SdkFixture.csproj -c Release -p:BaseLibDll='D:/mods/BaseLib/BaseLib.dll'
```

运行 `./build.ps1 -Workshop` 单独生成工坊版，输出到 `dist/workshop/CharaLib`。用 `checks/run.ps1 -Workshop -Mode PreviewIsolation` 配合 `-Runtime` 和 `-PreviewCards` 可测试仅预览的导入流程。

安装包提供 CharaLib、两种封面模板和 `pack.py`。源码的工具位于 `tools`。`checks/run.ps1` 可在专用游戏副本中运行 PNG、SDK、普通卡册和中断恢复测试，使用独立存档和模组目录。SDK 探针用到 BaseLib 与其兼容辅助模组。

在 v0.111.1 下构建探针时，把 `-p:GameDir` 指向该版本，并传入 `-p:CharaLibStableProbe=true`。用 `-ArtifactsPath` 指定独立构建输出，避免覆盖公测版探针。运行 PNG 测试时可用 `-SampleFile` 指定与测试游戏匹配的角色卡。

PNG 更新探针使用 `-Mode Update` 和专用角色包目录 `-UpdateFixture`。目录需包含永世沙漏的 `original.png`、提高版本号的 `update.png`，以及版本更高、初始化入口无效的 `broken.png`。首次用 `-UpdateCheck Queue`，之后以同一 `-Session` 加 `-Restore` 检查延迟安装、应用更新和失败恢复。
