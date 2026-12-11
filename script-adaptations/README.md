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
| 启动文件改名 | `entries`，填写文件名 |
| 新增启动方式 | `commands`，每项填写 `id`、`name` 和 `args`。参数直接传给已选的脚本入口 |
| 日志目录或文件改名 | `log.dirs` 填脚本目录内的相对路径，`log.pattern` 填文件名或通配模式，例如 `better-genshin-impact*.log` |
| 修正下载包匹配 | `download.repository` 填 `owner/repo`，`download.assetPatterns` 填发布资产名模式 |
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

## 我怎么验证

要提供项目图标，在 `icons/` 上传与项目 ID 同名的 PNG，并在[来源表](icons/SOURCES.md)添加一行。使用边长 32 至 128 像素的正方形 RGB 或 RGBA 图像，8 位、非隔行扫描，单张最多 32 KiB。例如蔚蓝助手使用 `icons/azurassistant.png`。更新现有图标时沿用文件名。

发起 PR，在说明中写明脚本版本、具体改动和验证依据。比如贴上官方文档链接，或说明实际日志位于 `debug/maafw.log`。修改面板规则时，在 `samples/` 添加几行脱敏日志和预期显示。把示例的 `exampleRule` 去掉即可测试同一 PR 里项目文件的规则。`expected` 为 `null` 时预期沿用原有显示。[MaaEnd 回放样例](samples/maaend-task-start.json)

到 PR 的「校验脚本适配」检查结果里查看错误字段、推荐值和样例回放。维护者在合并后发布，版本号和签名由工作流生成。

## 维护者发布

首次配置时生成 P-256 密钥，保存在自己的密钥存储里。把公钥 DER 的 Base64 写入仓库变量 `YOMORI_ADAPTATION_PUBLIC_KEY`，把 PEM 私钥写入 Actions Secret `YOMORI_ADAPTATION_SIGNING_KEY`。正常程序构建会把该公钥纳入客户端。

```sh
openssl genpkey -algorithm EC -pkeyopt ec_paramgen_curve:P-256 -out adaptation-signing.pem
openssl pkey -in adaptation-signing.pem -pubout -outform DER | openssl base64 -A
```

从 `main` 手动运行「发布脚本适配包」。成功后检查工作流记录的适配版本、SHA 和回读结果，客户端可以在「设置 → 版本更新」手动检查。修复已发布的错误配置时，先把适配源文件恢复为所需内容，再发布一个更高版本。

工作流把项目配置和图标分别签名，发布 `script-adaptations.json` 和 `script-adaptation-icons.json`。支持图标更新的客户端同时检查两份文件，图标可随适配更新即时显示。旧版客户端继续读取项目配置。

准备更新客户端的离线基线时，用 `python script-adaptations/build.py --rev <适配版本> --output winui3/src/Yomori.App/Presets/launch_presets.json` 从对应的已发布数据重新生成。客户端版本构建和需要编译的验证在 GitHub Actions 中运行。
