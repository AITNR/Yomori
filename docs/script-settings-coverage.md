# 脚本设置覆盖与验证

项目列表来自签名适配包；离线清单直接嵌入仓库的 `script-adaptations/projects/*.json`，无需另维护一套目录。以基线 `9d9172a` 计算共 75 项。

- **目录可见**不等于所有原生选项可编辑。下表记录候选配置路径和证据，不是 75 个 Windows 发行版的通过记录。
- 三种 Maa 前端按实际配置形态识别，目录前端标签不是证明。PI 支持导入与翻译，优先使用实例的真实取值；对于条件分支、运行时扫描和动态界面，仅展示有足够依据的选项。保存 MFAAvalonia 稳定 case 名时同步已存在的旧索引。
- ok-script 与独立脚本主要修改本身消费的 JSON/YAML 等配置。先关闭脚本，再保存和重开同一实例。遇到外部改动会拒绝覆盖，保存保留上一份备份。通用编辑只用于已存在且可识别的字段，不编辑数据库、注册表、资产、凭据或未知格式。
- 数据目录由用户自定义时，可以明确选择入口或配置文件。这里不自动改远程机器和其他账户。多个任务共用同一份配置时，都会读取修改。
- 三种 Maa 实例的差异见 [AUTO-MAS 的导入实现](https://github.com/AUTO-MAS-Project/AUTO-MAS/blob/main/app/task/MaaFW/tools/embedded/shell_instances.py) 与 [ProjectInterface V2](https://github.com/MaaXYZ/MaaFramework/blob/main/docs/zh_cn/3.3-ProjectInterfaceV2%E5%8D%8F%E8%AE%AE.md)。ok-script 的目录模式见 [项目原配置文档](https://github.com/AliceJump/ok-end-field/blob/HEAD/docs/en/config-export-import.md)。

| 项目 ID | 支持入口 | 配置位置 | 上游证据 |
|---|---|---|---|
| aalc | YAML | config.yaml | [源码/文档](https://github.com/KIYI671/AhabAssistantLimbusCompany/blob/main/module/config/config.py) |
| asu | YAML | info.yml、info_old.yml | [源码/文档](https://github.com/CHNZYX/Auto_Simulated_Universe/blob/main/utils/diver/config.py) |
| azurassistant | JSON | settings.json | [源码/文档](https://github.com/1848639272/AzurAssistant/blob/HEAD/installer/AzurAssistant.iss) |
| azurpilot | JSON / TOML | 核心任务实例 config/*.json、config/userconfig.toml；启动器 launcher.db 不编辑 | [源码/文档](https://github.com/wess09/AzurPilot/blob/HEAD/docs/modules/config.md) |
| baah | MFAAvalonia | config/instances/*.json；有 PI 时显示任务/选项 | [上游目录](https://github.com/BlueArchiveArisHelper/BAAH)；发行布局未核验 |
| baas | JSON | config/<实例>/config.json；自定义数据地址可手选 | [源码/文档](https://github.com/pur1fying/blue_archive_auto_script/blob/HEAD/core/config/config_set.py) |
| better-hsr-currency-wars | JSON | config.clean.json | [源码/文档](https://github.com/439awsl-hue/Better-HSR-Currency-Wars/blob/main/HsrCurrencyWarsCleanWpf/Core/ConfigStore.cs) |
| bgi | JSON | User/config.json | [源码/文档](https://github.com/babalae/better-genshin-impact/blob/HEAD/BetterGenshinImpact/Service/ConfigService.cs) |
| e7m | MFAAvalonia | config/instances/*.json；有 PI 时显示任务/选项 | [上游目录](https://github.com/Kirep-06/E7M)；发行布局未核验 |
| lalc | JSON | application-settings.json（外观、输入恢复、OCR）；自定义数据位置可手选 | [源码/文档](https://github.com/HSLix/LixAssistantLimbusCompany/blob/HEAD/src/lalc/application_settings.py) |
| m7a | YAML | userdata/config.yaml、旧版 config.yaml | [源码/文档](https://github.com/moesnow/March7thAssistant/blob/HEAD/utils/paths.py) |
| m9a | MFAAvalonia | config/instances/*.json；有 PI 时显示任务/选项 | [PI](https://github.com/MAA1999/M9A/blob/HEAD/interface.json) |
| maa-infinity-nikki | MXU | config/mxu-*.json；关闭对应进程后编辑其配置 | [PI](https://github.com/architect9331/MaaNikki/blob/HEAD/interface.json) |
| maa-prts | JSON | config/settings.json；不自动打开账号练度与 DPAPI 数据 | [源码/文档](https://github.com/OriginiumLab/MAA-PRTS/blob/HEAD/README.md) |
| maa-punish | MFW-PyQt6 | config/configs/*.json；包采用 MFW 上游布局时生效 | [源码/文档](https://github.com/overflow65537/MAA_Punish/blob/HEAD/README.md) |
| maa-verge | 文本配置 | 可发现 config/*.json，自定义根手选；尚未核验其他存储 | [源码/文档](https://github.com/maa-verge/maa-verge/blob/HEAD/services/backend/src/infrastructure/config.ts) |
| maa | JSON | config/gui.json（额外发现 gui.new.json） | [源码/文档](https://github.com/MaaAssistantArknights/MaaAssistantArknights/blob/HEAD/src/MaaWpfGui/Helper/ConfigurationHelper.cs) |
| maaadr | MFAAvalonia | config/instances/*.json；有 PI 时显示任务/选项 | [PI](https://github.com/Azureetude/MaaADr/blob/HEAD/assets/interface.json) |
| maaash | MFAAvalonia | config/instances/*.json；有 PI 时显示任务/选项 | [PI](https://github.com/moulai/MaaAshEchoes/blob/HEAD/assets/interface.json) |
| maabbb | MFW-PyQt6 | config/configs/*.json；只编辑可判定实际值的项 | [PI](https://github.com/miaojiuqing/Maa_bbb/blob/HEAD/assets/interface.json) |
| maabd2 | MFAAvalonia | config/instances/*.json；有 PI 时显示任务/选项 | [PI](https://github.com/sunyink/MFABD2/blob/HEAD/assets/interface.json) |
| maadudul | MFAAvalonia | config/instances/*.json；有 PI 时显示任务/选项 | [PI](https://github.com/kqcoxn/MaaDuDuL/blob/HEAD/interface.json) |
| maadxcb3 | MFAAvalonia | config/instances/*.json；有 PI 时显示任务/选项 | [PI](https://github.com/Halo629/MaaDxcb3/blob/HEAD/interface.json) |
| maaend | MXU | config/mxu-*.json（识别实例形态后才启用语义编辑） | [源码/文档](https://github.com/MaaEnd/MaaEnd/blob/v2/assets/interface.json) |
| maafgo | MFAAvalonia | config/instances/*.json；有 PI 时显示任务/选项 | [PI](https://github.com/xlxyvergil/MaaFgo/blob/HEAD/assets/interface.json) |
| maagakumasu | MFAAvalonia | config/instances/*.json；有 PI 时显示任务/选项 | [PI](https://github.com/SuperWaterGod/MaaGakumasu/blob/HEAD/assets/interface.json) |
| maagb | MFAAvalonia | config/instances/*.json；有 PI 时显示任务/选项 | [PI](https://github.com/KhazixW2/MaaGumballs/blob/HEAD/assets/interface.json) |
| maagc | MFAAvalonia | config/instances/*.json；有 PI 时显示任务/选项 | [PI](https://github.com/KhazixW2/MAAGC/blob/HEAD/assets/interface.json) |
| maagf2 | MFAAvalonia | config/instances/*.json；有 PI 时显示任务/选项 | [PI](https://github.com/DarkLingYun/MaaGF2Exilium/blob/HEAD/assets/interface.json) |
| maahbr | MFAAvalonia | config/instances/*.json；有 PI 时显示任务/选项 | [PI](https://github.com/KarylDAZE/Maa-HBR/blob/HEAD/assets/interface.json) |
| maakedr | MFAAvalonia | config/instances/*.json；有 PI 时显示任务/选项 | [PI](https://github.com/APPLe-DF/MaaKEDR/blob/HEAD/interface.json) |
| maakes | MFAAvalonia | config/instances/*.json；有 PI 时显示任务/选项 | [PI](https://github.com/miaojiuqing/Maa_Kes/blob/HEAD/assets/interface.json) |
| maalysk | MFAAvalonia | config/instances/*.json；有 PI 时显示任务/选项 | [PI](https://github.com/Witty36/MaaLYSK/blob/HEAD/assets/interface.json) |
| maamhxy | MFAAvalonia | config/instances/*.json；有 PI 时显示任务/选项 | [PI](https://github.com/gitlihang/Maa_MHXY_MG/blob/HEAD/interface.json) |
| maanikki | MFAAvalonia | config/instances/*.json；有 PI 时显示任务/选项 | [PI](https://github.com/7iko-07/MaaShiningNikki/blob/HEAD/assets/interface.json) |
| maanop | PI / 形态探测 | 检测安装包里的 PI 和实例配置，形态不匹配时手选 | [源码/文档](https://github.com/ArcherSore/MaaNOP/blob/HEAD/assets/interface.json) |
| maante | MXU | config/mxu-*.json；关闭对应进程后编辑其配置 | [PI](https://github.com/Maa-NTE/MaaNTE/blob/HEAD/assets/interface.json) |
| maapetit | MXU | config/mxu-*.json；关闭对应进程后编辑其配置 | [PI](https://github.com/architect9331/MaaPetit/blob/HEAD/interface.json) |
| maapvz | MFAAvalonia | config/instances/*.json；有 PI 时显示任务/选项 | [PI](https://github.com/Maa-Assistant-PVZ-The-best/MAAPVZ/blob/HEAD/assets/interface.json) |
| maaqnzl | MFAAvalonia | config/instances/*.json；有 PI 时显示任务/选项 | [PI](https://github.com/chenxing-ye/MaaQNZL/blob/HEAD/assets/interface.json) |
| maaresonance | MFAAvalonia | config/instances/*.json；有 PI 时显示任务/选项 | [PI](https://github.com/DaiMao204/MaaResonance/blob/HEAD/assets/interface.json) |
| maash | MFAAvalonia | config/instances/*.json；有 PI 时显示任务/选项 | [PI](https://github.com/LiliiPop/MaaSH/blob/HEAD/assets/interface.json) |
| maasnowbreak | MFW-PyQt6 | config/configs/*.json；只编辑可判定实际值的项 | [PI](https://github.com/overflow65537/MAA_SnowBreak/blob/HEAD/interface.json) |
| maasr | MFAAvalonia | config/instances/*.json；有 PI 时显示任务/选项 | [PI](https://github.com/AsterleedsGuild0/MaaStarResonance/blob/HEAD/assets/interface.json) |
| maatree | MFAAvalonia | config/instances/*.json；有 PI 时显示任务/选项 | [PI](https://github.com/caicai00001/MAATree/blob/HEAD/assets/interface.json) |
| maavc | MFAAvalonia | config/instances/*.json；有 PI 时显示任务/选项 | [PI](https://github.com/kpAjun/MaaVillageConquest/blob/HEAD/assets/interface.json) |
| maawoa | MFAAvalonia | config/instances/*.json；有 PI 时显示任务/选项 | [PI](https://github.com/huzesama/MaaWoA/blob/HEAD/interface.json) |
| maayuan | MFAAvalonia | config/instances/*.json；有 PI 时显示任务/选项 | [PI](https://github.com/syoius/MaaYuan/blob/HEAD/assets/interface.json) |
| maayys | MXU | config/mxu-*.json；关闭对应进程后编辑其配置 | [PI](https://github.com/TanyaShue/MaaYYs/blob/HEAD/interface.json) |
| mabrowndust2 | MXU | config/mxu-*.json；关闭对应进程后编辑其配置 | [PI](https://github.com/alkaidjin/Maa-Assistant-Browndust2/blob/HEAD/interface.json) |
| mak | MXU | config/mxu-*.json；关闭对应进程后编辑其配置 | [PI](https://github.com/Hollow-YK/MaaAssistantKedrgame/blob/HEAD/assets/interface.json) |
| man | MaaPiCli | config/maa_pi_config.json（须为该发行版已有文件） | [源码/文档](https://github.com/duorua/MaaAutoNaruto_cli/blob/HEAD/tools/ci/install_cli.py) |
| matr | MFAAvalonia | config/instances/*.json；有 PI 时显示任务/选项 | [PI](https://github.com/NotZoruak/MATR/blob/HEAD/assets/interface.json) |
| mbcctools | MFAAvalonia | config/instances/*.json；有 PI 时显示任务/选项 | [PI](https://github.com/quietlysnow/MBCCtools/blob/HEAD/interface.json) |
| mcca | MFAAvalonia | config/instances/*.json；有 PI 时显示任务/选项 | [PI](https://github.com/MaaXYZ/MCCA/blob/HEAD/assets/interface.json) |
| mccframework | MFAAvalonia | config/instances/*.json；有 PI 时显示任务/选项 | [当前适配](../script-adaptations/projects/mccframework.json)；本轮未取得源码树 |
| met | MXU | config/mxu-*.json；关闭对应进程后编辑其配置 | [PI](https://github.com/Shaw-W/MET/blob/HEAD/assets/interface.json) |
| mmleo | MFAAvalonia | config/instances/*.json；有 PI 时显示任务/选项 | [PI](https://github.com/fictionalflaw/MMleo/blob/HEAD/assets/interface.json) |
| mr3a | MFAAvalonia | config/instances/*.json；有 PI 时显示任务/选项 | [PI](https://github.com/originalsage/MR3A/blob/HEAD/assets/interface.json) |
| mra | MFAAvalonia | config/instances/*.json；有 PI 时显示任务/选项 | [PI](https://github.com/Saratoga-Official/MRA/blob/HEAD/assets/interface.json) |
| nikkeautoscript | JSON | config/<实例>.json，排除模板及运行时缓存字段 | [源码/文档](https://github.com/megumiss/NIKKEAutoScript/blob/HEAD/module/config/config.py) |
| okap | ok-script | configs/*.json；兼容部分便携安装的 working/configs | [上游目录](https://github.com/longer-sausage/ok-ap)；发行布局未核验 |
| okef | ok-script | configs/*.json；兼容部分便携安装的 working/configs | [上游目录](https://github.com/AliceJump/ok-end-field)；发行布局未核验 |
| oketheria | ok-script | configs/*.json；兼容部分便携安装的 working/configs | [上游目录](https://github.com/ok-oldking/ok-etheria)；发行布局未核验 |
| okgf2 | ok-script | configs/*.json；兼容部分便携安装的 working/configs | [上游目录](https://github.com/AliceJump/ok-gf2)；发行布局未核验 |
| okgi | ok-script | configs/*.json；兼容部分便携安装的 working/configs | [当前适配](../script-adaptations/projects/okgi.json)；本轮未取得源码树 |
| okkes | ok-script | configs/*.json；兼容部分便携安装的 working/configs | [当前适配](../script-adaptations/projects/okkes.json)；本轮未取得源码树 |
| oknte | ok-script | configs/*.json；兼容部分便携安装的 working/configs | [上游目录](https://github.com/BnanZ0/ok-nte)；发行布局未核验 |
| okonmyoji | ok-script | configs/*.json；兼容部分便携安装的 working/configs | [上游目录](https://github.com/YunLiuZ/ok-Onmyoji)；发行布局未核验 |
| okww | ok-script | configs/*.json；兼容部分便携安装的 working/configs | [上游目录](https://github.com/ok-oldking/ok-wuthering-waves)；发行布局未核验 |
| onmyoji-desktop-assistant | YAML | data/config.yaml | [源码/文档](https://github.com/AquamarineCyan/OnmyojiDesktopAssistant/blob/HEAD/src/utils/config.py) |
| slimeim | MFAAvalonia | config/instances/*.json；有 PI 时显示任务/选项 | [PI](https://github.com/miaojiuqing/SLIMEIM_Maa/blob/HEAD/assets/interface.json) |
| sra | JSON | %APPDATA%/SRA/settings.json 与 configs/*.json（仅当前用户） | [源码/文档](https://github.com/Shasnow/StarRailAssistant/blob/HEAD/SRAFrontend/SRAFrontend/Data/DataPath.cs) |
| ssah | MFAAvalonia | config/instances/*.json；有 PI 时显示任务/选项 | [PI](https://github.com/MaaStellaSora/MaaStellaSora/blob/HEAD/assets/interface.json) |
| zzz | YAML | config/*.yml、已有实例子目录 | [源码/文档](https://github.com/OneDragon-Anything/ZenlessZoneZero-OneDragon/blob/HEAD/src/one_dragon/base/config/yaml_config.py) |

四个优先类别的更严格行为及公开发行版证据见[专项适配与验证](script-settings-representatives.md)。

## 可重复验证

1. 离线目录与导航：`python winui3/tests/verify_script_settings_catalog.py`，无需编译或读取用户配置。
2. 在 GitHub Actions 的「校验脚本设置目录和持久化」运行 `ScriptSettingsChecks`。夹具覆盖 PI 导入、三种 Maa 实例形态、JSONC/YAML 原编码和注释、凭据、冲突及备份。夹具通过代表协议实现，不代表所有项目版本都已实际运行。
3. 云端编译通过后，用同一 SHA 的便携包验证真实界面。先绑定隔离测试安装和空白/脱敏配置，不碰已有安装、不启动游戏队列。按前端核验修改、保存回读、重新打开脚本读取实际值，再将实测版本和结果写进矩阵。只删除本任务下载的副本。

本轮发行资源静态抽查：E7M 官方 Windows 资源包 v1.3.3，SHA-256 `32233e9f1d2421fd73bfdfed6878b3fb9fe8294fd9f5f30a5566b4fcc12dd511`。包内根目录有 `interface.json`，声明 14 个任务、6 个选项，包含开关、单选、多选和输入；未运行 E7M 或验证实例实际写盘。
