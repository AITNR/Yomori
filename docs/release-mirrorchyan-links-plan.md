# Yomori 发布说明添加 Mirror 酱链接计划书

## 范围

在后续 GitHub Release 正文末尾追加以下两项，顺序和 URL 参数按需求保留。

- [Mirror 酱下载 Yomori](https://mirrorchyan.com/zh/projects?rid=Yomori&source=Yomori_github_release)
- [Mirror 酱使用指南](https://mirrorchyan.com/zh/get-start?source=Yomori_github_release)

覆盖 CI 独立归档 `build-*`、`pr-*`，滚动测试版 `test-build`，以及正式版 `v*`（含草稿）。范围限于本次改动生效后生成的 Yomori 应用 Release 正文。

## 接入点和数据流

1. [`.github/workflows/ci.yml` 的 `archive` 作业](../.github/workflows/ci.yml#L140) 在 `notes.md` 的使用说明之后追加两条 Markdown 链接，再由现有 `gh release create --notes-file notes.md` 发布构建归档。push、手动 CI 和同仓库 PR 共用此路径。
2. [`.github/workflows/ci.yml` 的 `rolling` 作业](../.github/workflows/ci.yml#L269) 在 `test-build` 的 `notes.md` 末尾追加相同的两条链接，再随现有资产发布。
3. [`.github/workflows/release.yml` 的 `创建 Release` 步骤](../.github/workflows/release.yml#L93) 保留手填说明写入 `notes.md` 的路径。说明留空时，用 `gh api --method POST "repos/$GITHUB_REPOSITORY/releases/generate-notes" -f "tag_name=v$VER" -f "target_commitish=$GITHUB_SHA" --jq '.body'` 将 GitHub 生成的变更列表写入同一文件。两条路径都在文件末尾先写一个空行，再写两个链接，最后用 `--notes-file notes.md` 创建 Release。正式版标题、草稿或公开发布选项和资产参数继续由原步骤传入。

## 边界和异常处理

- 自动生成正式版说明失败时，由现有 `set -euo pipefail` 终止创建步骤，避免把缺失变更列表的说明发出去。
- CI 重跑时，现有步骤重新生成正文文件。每个模板只追加一次这两条链接。
- 外部 fork PR 的成功构建由 Actions 提供产物，当前权限下没有对应的 Release 正文。

## 验证和验收

- 本地解析两份工作流并检查修改的 Bash 片段。用模拟 `gh` 响应检查正式版手填、自动生成、草稿和生成失败分支，同时检查 CI 的两种正文模板。验证原正文在前，两条链接为最后两个非空行，链接文字可点击且查询参数与需求完全一致。
- 云端以实际 Actions 运行和对应提交为准。对有权创建归档的 CI 运行检查 `build-*` 或 `pr-*` 正文，主分支 push 另查 `test-build`。正式版发布获得授权后，检查相应 `v*` 草稿或公开 Release 的正文及原有资产，并确认手填说明或 GitHub 自动变更列表出现在链接之前。
