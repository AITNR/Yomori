# Mirror酱项目分类与文档地址

> 这里记录旧版目录调研，不是当前支持列表。维护入口见[脚本适配库](../script-adaptations/README.md)与[热更新和兼容性](../llmdoc/scripts/adaptations.mdx)。[启动资料](Mirror酱自动化项目命令行启动能力.xlsx)与[日志路径资料](Mirror酱项目日志位置速查.xlsx)中的未核实项目不能当作已适配。

- 数据源：<https://mirrorchyan.com/zh/projects> 页面内嵌数据（共 **93** 个项目，平台自带分类只有 `GameTools` 86 / `Dependencies` 7）
- 抓取时间：2026-10-28
- 判定依据：项目简介 + 官方仓库/站点内容。平台**不区分"是否自动化"**，下表为人工判定结果
- 文档地址：优先官方文档站的具体文档页；无独立文档站的取仓库 `docs/` 目录；两者都没有的取仓库主页（README 即文档），标「（README）」
- 可达性：上表链接在 2026-10-28 抓取期间逐个探测过（返回 200）；仅 `ok-script.com`（4 条）、`oea.biohazard.top` 当时本机网络不通，其余均返回 200
- 已知限制：`docs/` 目录只说明"有文档"，不保证该目录里已写明命令行参数；需要启动参数的项目仍以本机实测为准

## 一、结论

| 类别 | 数量 | 含义 |
|---|---|---|
| 游戏自动化 | 66 | 用图像识别 / 模拟输入替人打游戏日常 |
| 自动化基础设施 | 10 | 框架、GUI、管理器、模拟器 —— 不是助手本身，但是助手的运行底座 |
| 非自动化 | 17 | 工具类应用，与"自动跑任务"无关 |

## 二、游戏自动化（按技术栈分组）

> 技术栈决定命令行形态：MaaFramework 系通常靠 `--autostart`（先在上游界面勾任务）；ok-script 系是 `-t N -e`；
> 自研项目各不相同（三月七 `daily -e`、BetterGI `startOneDragon`、一条龙 `-o -c`）。

### 2.1 MaaFramework 系（45 项）

| resource | 名称 | 游戏 | 文档地址 |
|---|---|---|---|
| MAA | MAA | 明日方舟 | https://maa.plus/docs/zh-cn/ |
| MaaEnd | MaaEnd | 终末地 | https://github.com/MaaEnd/MaaEnd/blob/v2/README.md |
| M9A | M9A | 重返未来：1999 | https://1999.fan/zh_cn/manual/newbie.html |
| MaaYuan | MaaYuan | 代号鸢 / 如鸢 | https://maayuan.com/Manual/Overview.html |
| MaaYYs | MaaYYs | 阴阳师 | https://github.com/TanyaShue/MaaYYs/tree/main/doc |
| MFABD2 | MaaBD2 | 棕色尘埃2 | https://github.com/sunyink/MFABD2/tree/main/docs |
| MaaNTE | MaaNTE | 异环 | https://github.com/1bananachicken/MaaNTE （README） |
| MAA_Punish | MAA_Punish | 战双帕弥什 | https://github.com/overflow65537/MAA_Punish/tree/main/docs |
| MaaFgo | MaaFgo | FGO | https://github.com/xlxyvergil/MaaFgo/tree/main/docs |
| MaaAutoNaruto | 火影忍者手游MAA | 火影忍者手游 | https://github.com/duorua/narutomobile/tree/main/docs |
| MATR | MATR | 刀剑乱舞 | https://github.com/NotZoruak/MATR （README） |
| Maa_bbb | 识宝小助手 | 崩坏3 | https://github.com/miaojiuqing/Maa_bbb/tree/main/docs |
| MaaPVZ | MaaPVZ | 植物大战僵尸2 | https://github.com/Maa-Assistant-PVZ-The-best/MAAPVZ/tree/main/docs |
| MaaADr | MaaADr | 龙脉R | https://github.com/Azureetude/MaaADr/tree/main/docs |
| SSAH | MaaStellaSora | 星塔旅人 | https://github.com/MaaStellaSora/MaaStellaSora/tree/main/docs |
| Maa-Assistant-Browndust2 | Maa-Assistant-Browndust2 | 棕色尘埃2 | https://github.com/alkaidjin/Maa-Assistant-Browndust2 （README） |
| MaaGF2Exilium | MaaGF2Exilium | 少女前线2：追放 | https://github.com/DarkLingYun/MaaGF2Exilium/tree/main/docs |
| MaaGB | MaaGumballs | 不思议迷宫 | https://maagb.xyz/docs/zh_cn/manual/%E5%8A%9F%E8%83%BD%E4%BB%8B%E7%BB%8D.html |
| MaaKes | Maa_KES | 卡厄思梦境 | https://github.com/miaojiuqing/Maa_Kes/tree/main/docs |
| MaaLYSK | MaaLYSK | 恋与深空 | https://github.com/Witty36/MaaLYSK/blob/main/docs/index.md |
| MaaGakumasu | MaaGakumasu | 学园偶像大师 | https://github.com/SuperWaterGod/MaaGakumasu/tree/main/docs |
| MBCCtools | MBCCtools | 无期迷途 | https://github.com/quietlysnow/MBCCtools （README） |
| MCCA | MCCA | 交错战线 | https://github.com/MaaXYZ/MCCA （README） |
| MaaJR | MRA | 战舰少女R | https://github.com/Saratoga-Official/MRA/tree/main/docs |
| Maa_MHXY_MG | Maa_MHXY_MG | 梦幻西游手游 | https://github.com/gitlihang/Maa_MHXY_MG/tree/main/docs |
| MAATree | MAATree | 悠久之树 | https://github.com/caicai00001/MAATree/tree/main/docs |
| SLIMEIM_Maa | SLIMEIM_Maa | 魔王与龙的建国谭 | https://github.com/miaojiuqing/SLIMEIM_Maa/tree/main/docs |
| MR3A | MR3A | 忍者必须死3 | https://github.com/originalsage/MR3A/tree/main/docs |
| MaaDuDuL | MaaDuDuL | 嘟嘟脸恶作剧 | https://mddl.codax.site/docs/ |
| Maa-HBR | Maa-HBR | 炽焰天穹 | https://github.com/KarylDAZE/Maa-HBR/tree/main/docs |
| MMleo | MMleo | 偶像梦幻祭2 | https://github.com/fictionalflaw/MMleo/tree/main/docs |
| MAA_SnowBreak | MAA_SnowBreak | 尘白禁区 | https://github.com/overflow65537/MAA_SnowBreak/tree/main/docs |
| MCC_Framework | MCC_Framework | 交错战线（开发中） | https://github.com/MAACrossCore/MCC_Framework/tree/main/docs |
| MaaKEDR | MaaKEDR | 雪松 | https://github.com/APPLe-DF/MaaKEDR/tree/main/docs |
| MaaResonance | MaaResonance | 雷索纳斯 | https://github.com/DaiMao204/MaaResonance/tree/main/docs |
| MaaAshEchoes | MaaAshEchoes | 白荆回廊 | https://github.com/moulai/MaaAshEchoes （README） |
| MaaWoA | MaaWoA | 机场世界 | https://github.com/huzesama/MaaWoA （README） |
| MaaDxcb3 | MaaDxcb3 | 地下城堡3 | https://github.com/Halo629/MaaDxcb3 （README） |
| MaaQNZL | MaaQNZL | 千年之旅 | https://github.com/chenxing-ye/MaaQNZL/tree/main/docs |
| MaaShiningNikki | MaaShiningNikki | 闪耀暖暖 | https://github.com/7iko-07/MaaShiningNikki/tree/main/docs |
| MaaStarResonance | MaaStarResonance | 星痕共鸣 | https://github.com/AsterleedsGuild0/MaaStarResonance/tree/main/docs |
| MaaVillageConquest | MaaVillageConquest | 村长征战团 | https://github.com/kpAjun/MaaVillageConquest/tree/main/docs |
| MAAGC | MaaGC | 诸神皇冠 | https://github.com/KhazixW2/MAAGC/tree/main/docs |
| MaaSH | MaaSH | 时空中的绘旅人 | https://github.com/LiliiPop/MaaSH/tree/main/docs |
| BAAH | BAAH 爱丽丝助手 | 碧蓝档案 | https://github.com/BlueArchiveArisHelper/BAAH/tree/main/docs |

### 2.2 ok-script 系（8 项）

| resource | 名称 | 游戏 | 文档地址 |
|---|---|---|---|
| okww | 鸣潮 ok-ww | 鸣潮 | https://ok-script.com/ok-ww/ |
| ok-nte-zip | 异环 ok-nte | 异环 | https://ok-script.com/ok-nte/ |
| okgi | 原神 ok-gi | 原神 | https://github.com/ok-oldking/ok-genshin-impact （README） |
| okgf2 | 少前2 ok-gf2 | 少女前线2：追放 | https://github.com/AliceJump/ok-gf2/tree/master/docs |
| ok-end-field | 终末地 ok-ef | 终末地 | https://ok-script.com/ok-end-field/ |
| ok-kes | ok-kes | 卡厄思梦境 | https://ok-script.com/ok-kes/ |
| ok-Onmyoji | ok-Onmyoji | 阴阳师 | https://github.com/YunLiuZ/ok-Onmyoji/tree/master/docs |
| ok-etheria | ok-er - 伊瑟 | 伊瑟 | https://github.com/ok-oldking/ok-etheria （README） |

### 2.3 自研 / 独立框架（13 项）

| resource | 名称 | 游戏 | 文档地址 |
|---|---|---|---|
| March7thAssistant | 三月七小助手 | 崩坏：星穹铁道 | https://m7a.top/#/assets/docs/Tutorial |
| BGI | BetterGI | 原神 | https://bettergi.com/feats/command/introduce.html |
| ZZZ-OneDragon | 绝区零 一条龙 | 绝区零 | https://one-dragon.com/zzz/zh/home.html |
| StarRailAssistant | SRA | 崩坏：星穹铁道 | https://starrailassistant.top/ |
| AALC | AALC | 边狱公司 | https://github.com/KIYI671/AhabAssistantLimbusCompany （README） |
| LALC | LALC | 边狱公司 | https://github.com/HSLix/LixAssistantLimbusCompany/tree/main/doc |
| BAAS | BAAS | 蔚蓝档案 | https://baas.wiki/usage_doc/features.html |
| ArkLights | 明日方舟速通 | 明日方舟 | https://github.com/AegirTech/ArkLights/tree/master/docs |
| ASU | 模拟宇宙自动化 | 崩坏：星穹铁道 | https://github.com/CHNZYX/Auto_Simulated_Universe （README） |
| Auto_Resonance | Auto_Resonance | 雷索纳斯 | https://github.com/Night-stars-1/Auto_Resonance （README） |
| OnmyojiDesktopAssistant | OnmyojiDesktopAssistant | 阴阳师桌面版 | https://github.com/AquamarineCyan/OnmyojiDesktopAssistant/tree/main/docs |
| BetterNTE | BetterNTE | 异环 | https://github.com/BetterAutoFramework/BetterNTE/tree/main/docs |
| Better-HSR-Currency-Wars | Better HSR-Currency Wars | 崩坏：星穹铁道 | https://github.com/439awsl-hue/Better-HSR-Currency-Wars （README） |

## 三、自动化基础设施（10 项）

| resource | 名称 | 作用 | 文档地址 |
|---|---|---|---|
| AUTO_MAS | AUTO-MAS | 多脚本 / 多配置统一管理与任务流编排 | https://doc.auto-mas.top/ |
| OneDragon-ScriptChainer | 千机链 | 脚本链式调用器（顺序起停 + 完成判定 + 通知） | https://one-dragon.com/tools/zh/script_chainer.html |
| MaaFramework | MaaFramework | 图像识别自动化黑盒测试框架（下游助手的内核） | https://github.com/MaaXYZ/MaaFramework/tree/main/docs |
| MFAAvalonia | MFAAvalonia | MaaFramework 通用 GUI（多数助手的实际界面） | https://github.com/MaaXYZ/MFAAvalonia/tree/master/docs |
| MFAWPF | MFAWPF | MaaFramework 旧版 WPF GUI（已并入 MFAAvalonia） | https://github.com/SweetSmellFox/MFAWPF/tree/master/docs |
| MFW-PyQt6 | MFW-PyQt6 | MaaFramework 的 PyQt6 GUI | https://github.com/overflow65537/MFW-PyQt6/tree/main/docs |
| MXU | MXU | MaaFramework 新一代 Tauri GUI | https://github.com/MaaXYZ/MXU/tree/main/docs |
| ok-script-app | ok-script 按键精灵 | ok-script 框架 / 按键精灵，用于快速开发自动化脚本 | https://ok-script.com/app/ |
| ModAVD | ModAVD（魔改 AVD） | 给挂机脚本用的安卓模拟器 | https://github.com/ModAVD/ModAVD/tree/main/docs |
| MaaCommonAssets | MaaCommonAssets | MaaFramework 通用资源包 | https://github.com/MaaXYZ/MaaCommonAssets （README） |

## 四、非自动化（17 项，排除）

| resource | 名称 | 排除原因 | 文档地址 |
|---|---|---|---|
| LLC_MOD_Toolbox | LocalizeLC | 边狱公司中文本地化语言包，不改动游戏操作 | https://www.zeroasso.top |
| PCL2-CE | PCL-CE | Minecraft 启动器 | https://www.pclc.cc/projects/pcl-ce |
| ArkPetsApp | Ark-Pets | 桌面宠物，无任务自动化 | https://arkpets.harryh.cn/?from=mc |
| floral | 花笺 Floral Notepaper | 桌面便签 | https://github.com/Achilng/floral-notepaper （README） |
| NTE-Drive-Calc | 异环驱动计算器 | 数值计算器 | https://github.com/hxwd94666/NTE-Drive-Calculator/tree/main/docs |
| ReveriePaint | ReveriePaint | 绘画应用（Android） | https://reveriepaint.lanrhyme.top |
| SnapHutaoRemastered | 胡桃重制版 | 原神工具箱（养成计算 / 成就 / 抽卡记录），不自动操作游戏 | https://github.com/SnapHutaoRemasteringProject/Snap.Hutao.Remastered/tree/main/docs |
| OEA | OEA | OCR 识别终末地档案库并同步到地图集，属辅助录入工具 | https://oea.biohazard.top/ |
| SkiHide | SkiHide | 窗口隐藏工具 | https://skihide.xyz |
| MicYou | MicYou | 手机当麦克风 | https://micyou.top |
| Haiyu | Haiyu | 库洛第三方启动器（下载 / 更新 / 启动），非自动打本 | https://github.com/HaiyuGame/Haiyu （README） |
| IMAO | IMAO | 鸣潮地图叠加工具 | https://github.com/kahvia-d/IMAO （README） |
| FFmpegFreeUI | FFmpegFreeUI | ffmpeg 图形外壳 | https://ffmpegfreeui.top |
| MangaProof | MangaProof | 漫画翻译 QA 工作台 | https://github.com/gunfub/MangaProof/tree/master/docs |
| UndertaleModTool-Genouka | UndertaleModTool（Genouka 分支） | GameMaker 游戏解包 / 反编译 | https://github.com/Genouka/UndertaleModTool （README） |
| Polymerium | Polymerium | Minecraft 实例管理器 | https://github.com/d3ara1n/Polymerium （README） |
| dotnet10 | .NET Desktop Runtime 10 | .NET 桌面运行时（依赖项，非应用） | https://dotnet.microsoft.com/en-us/download/dotnet/10.0 |

