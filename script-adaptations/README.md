# 给 Yomori 提交脚本适配

## 我想添加一个脚本

在 GitHub 网页打开 `script-adaptations/projects/`，创建 `<脚本-id>.json`。ID 使用小写字母、数字、连字符或下划线。现有任务靠文件名里的 ID 识别项目，后续更新保留原文件名。

最小示例来自 [M9A](projects/m9a.json)。如果脚本使用 MFAAvalonia，加上 `"frontend": "mfaa"` 就能复用公用启动和日志设置。其他前端 ID 见 [公共前端](frontends.json)。

```json
{
  "name": "M9A",
  "game": "重返未来：1999",
  "entries": ["M9A.exe"],
  "source": "https://1999.fan/zh_cn/manual/newbie.html",
  "frontend": "mfaa"
}
```

## 我想修正已有适配

打开项目 JSON，只编辑需要修改的字段。`log` 配置整组覆盖前端的日志设置，复制前端的 `log` 后修改对应值即可保留其他选项。

| 场景 | 修改字段 |
| --- | --- |
| 启动文件改名或增加便携版入口 | `entries`，填写发行包里的实际文件名，支持 `.exe`、`.cmd`、`.bat`、`.py` |
| 新增启动方式 | `commands`，每项填写 `id`、`name` 和 `args`。参数直接传给已选的脚本入口 |
| 日志目录或文件改名 | `log.dirs` 填脚本目录内的相对路径，`log.pattern` 填文件名或通配模式，例如 `better-genshin-impact*.log` |
| 修正下载包匹配 | `download.repository` 填 `owner/repo`，`download.assetPatterns` 填发布资产名模式 |
| 添加 Mirror 酱下载 | `mirrorChyanRid` 填 Mirror 酱项目链接中的 `rid`。在 `manualHint` 标明镜像提供的区服和包型，在 PR 说明附上上游发布依据 |
| 启用安装到所选目录 | `installer.engine` 填 `nsis` 或 `inno`，在 `entries` 登记安装后的 EXE。GitHub 安装包使用已匹配的 EXE 资产。确认 Mirror 酱提供同类安装包后可填写 `installer.mirror: true` |
| 调整面板短句 | `logRules` 填 `file`、`contains`、`text`，可选 `kind` 控制呈现。需要提取日志里的名字时，可用 `regex` 替代 `contains`，用 `${名称}` 引用命名捕获 |

简单的面板规则示例。

```json
{
  "file": "maafw.log",
  "contains": "[msg=Tasker.Task.Starting]",
  "text": "▶ 任务开始",
  "kind": "TaskStart"
}
```

`kind` 可用 `Notice`、`Node`、`TaskStart`、`TaskDone`、`TaskFail` 或 `Warn`，省略时用 `Notice`。规则按填写顺序试匹配，命中后只改那条日志的面板显示。正则采用 .NET 非回溯语法。远程通道按保存的单个日志文件模式确定匹配范围，建议让 `file` 与该项目的 `log.pattern` 一致。现有专用解析器负责多行合并和状态跟踪。

## 我想提交或更换脚本图标

1. 在 [`projects/`](projects/) 找到项目 JSON。用它的文件名作为图标名，把 `.json` 改成 `.png`。例如 [`projects/azurassistant.json`](projects/azurassistant.json) 对应 [`icons/azurassistant.png`](icons/azurassistant.png)。新项目可以在同一个 PR 里提交 JSON 和图标。
2. 把图标导出为正方形 PNG，边长 32 至 128 像素，文件不超过 32 KiB。使用每通道 8 位的 RGB 或 RGBA，关闭隔行扫描。如果需要透明背景，使用 RGBA。
3. 在 GitHub 上 Fork 本仓库，在自己的分支里打开 [`script-adaptations/icons/`](icons/)，选择 **Add file → Upload files** 上传 PNG。更换已有图标时沿用原文件名。
4. 在同一分支编辑 [`icons/SOURCES.md`](icons/SOURCES.md)，为项目新增或更新一行。上游提供图标时链接到原图文件。自己绘制时注明作者和授权方式。可参考[蔚蓝助手的来源记录](icons/SOURCES.md#社区脚本图标来源)。
5. 向 `AITNR/Yomori` 的 `main` 发起 PR，把 PNG 和来源表一并提交。在 PR 里贴一张预览，并查看「校验脚本适配」的结果。仅提交图标时可以沿用现有项目 JSON。维护者合并并发布适配包后，支持图标热更新的客户端可在「设置 → 版本更新」检查脚本适配。

## 我怎么验证

发起 PR，在说明中写明脚本版本、具体改动和验证依据。比如贴上官方文档链接，或说明实际日志位于 `debug/maafw.log`。修改面板规则时，在 `samples/` 添加几行脱敏日志和预期显示。把示例的 `exampleRule` 去掉即可测试同一 PR 里项目文件的规则。`expected` 为 `null` 时预期沿用原有显示。[MaaEnd 回放样例](samples/maaend-task-start.json)

到 PR 的「校验脚本适配」检查结果里查看错误字段、推荐值和样例回放。维护者在合并后发布，版本号和签名由工作流生成。

## 维护者发布

首次配置时生成 P-256 密钥，保存在自己的密钥存储里。把公钥 DER 的 Base64 写入仓库变量 `YOMORI_ADAPTATION_PUBLIC_KEY`，把 PEM 私钥写入 Actions Secret `YOMORI_ADAPTATION_SIGNING_KEY`。正常程序构建会把该公钥纳入客户端。

```sh
openssl genpkey -algorithm EC -pkeyopt ec_paramgen_curve:P-256 -out adaptation-signing.pem
openssl pkey -in adaptation-signing.pem -pubout -outform DER | openssl base64 -A
```

从 `main` 手动运行「发布脚本适配包」。成功后检查工作流记录的适配版本、SHA 和回读结果，客户端可以在「设置 → 版本更新」手动检查。修复已发布的错误配置时，先把适配源文件恢复为所需内容，再发布一个更高版本。

发布含 `installer` 字段的适配包前，先交付支持该字段的客户端，将工作流的 `min_app_version` 设为首个兼容的客户端版本。

工作流把项目配置和图标分别签名，发布 `script-adaptations.json` 和 `script-adaptation-icons.json`。支持图标更新的客户端同时检查两份文件，图标可随适配更新即时显示。旧版客户端继续读取项目配置。

准备更新客户端的离线基线时，用 `python script-adaptations/build.py --rev <适配版本> --output winui3/src/Yomori.App/Presets/launch_presets.json` 从对应的已发布数据重新生成。客户端版本构建和需要编译的验证在 GitHub Actions 中运行。
