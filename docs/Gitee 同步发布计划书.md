# Gitee 同步发布计划书

- 范围：GitHub Actions 发布流程（`.github/workflows/release.yml`、`.github/workflows/ci.yml`）
- 目标仓库：`https://gitee.com/AITNR/Yomori`（与 GitHub `AITNR/Yomori` 对应）
- 凭据：GitHub 仓库 Secret `GITEE_TOKEN`（用户已添加），权限需覆盖 `projects`（Release 与附件上传）

---

## 1. 需求

1. GitHub 每次**正式发布**（`release.yml` 手动触发的 `vX.Y.Z`）完成后，自动在 Gitee 创建同 tag 的 Release，并上传安装版与绿色版。
2. GitHub **测试版**也同步到 Gitee：`ci.yml` 的固定归档 `build-N` / `pr-N-M` 以及滚动 `test-build`，在 Gitee 侧创建对应 Release 并上传附件。
3. 同步失败**不得影响 GitHub 侧发布**（独立 job，允许失败但要在 Actions 里可见）。
4. 不改变现有 MirrorChyan 触发、GitHub Release 内容与产物命名。

---

## 2. 现状核查

- `.github/workflows/release.yml`：`build` → `release` 两个 job。`release` 里 `gh release create "v$VER"` 上传 `dist/$SETUP`、`dist/$ZIP`，随后触发 MirrorChyan 两个工作流。**无 Gitee 相关逻辑。**
- `.github/workflows/ci.yml`：`build` → `archive`（每个 run 发 `build-N` 或 `pr-N-M` 预发布）→ `rolling`（`main` push 时删除并重建 `test-build` 预发布）。**无 Gitee 相关逻辑。**
- 当前正式版资产大小：`Yomori-2.6.4-setup.exe` ≈ 59.5 MB，`Yomori-winui3-2.6.4-x64.zip` ≈ 83.2 MB（`gh release view` 实测）。
- Gitee OpenAPI 5（`/api/v5/doc_json` 实测）：
  - `POST /v5/repos/{owner}/{repo}/releases`，formData：`tag_name`、`name`、`body`（必填），`prerelease`、`target_commitish`、`access_token`。
  - `POST /v5/repos/{owner}/{repo}/releases/{release_id}/attach_files`，multipart 字段 `file`。
  - 没有现成官方 Action，用 `curl` 脚本调用即可。
- Gitee 未认证访问该仓库 API 返回 401（仓库为私有或需 token），因此**所有请求都必须带 `access_token`**。
- 本地与 GitHub 远端均无 Gitee remote（`git remote -v` 只有 `origin`）。

---

## 3. 关键限制与决策

### 3.1 代码与 tag 同步

- Gitee Release 的 `tag_name` 要求 tag 已存在于仓库；Gitee 的 `POST releases` 不会自动建 tag。
- 决策：在同步脚本里先 `git push https://oauth2:$GITEE_TOKEN@gitee.com/AITNR/Yomori.git HEAD:refs/heads/main --tags`（仅正式版与 `main` push 时），把对应 tag 与 `main` 推过去。
- 测试版：`build-N` / `pr-N-M` 不推送 tag（Gitee 仓库不需要承载每个 CI tag），只创建 Gitee Release 并挂附件；Gitee 是否接受不存在的 tag 需在实施时验证，若拒绝则改为只同步 `test-build` 滚动版，固定归档仅在 GitHub 保留。

### 3.2 附件大小

- Gitee Release 单附件上限（社区实测约 100 MB，官方未明示）可能卡住绿色版（83 MB）接近上限，且 Gitee 对大附件可能限速或拒绝。
- 决策：**先都传**；若 `attach_files` 返回超限错误，记录到 job summary 并在 Gitee Release body 追加「绿色版过大，请到 GitHub 下载」提示，不阻塞另一个附件。

### 3.3 滚动测试版 `test-build`

- `ci.yml` 每次 `main` push 都会删除重建 `test-build`。Gitee 侧同样做法：先 `DELETE /releases/{id}`（按 tag 查），再 `POST` 新建，避免旧附件残留。
- 固定归档 `build-N` / `pr-N-M` 直接新建；重跑同 run 时先删同 tag 的 Gitee Release 再建（与 GitHub 侧逻辑一致）。

### 3.4 草稿

- `release.yml` 的 `draft: true` 时 GitHub 不公开 Release。Gitee 没有草稿概念：**草稿不触发 Gitee 同步**，等正式公开后手动重跑同步或由用户再触发。计划里按 `!inputs.draft` 作为同步条件。

### 3.5 失败隔离

- Gitee 同步做成 `release.yml` 里的独立 job `sync-gitee`（`needs: release`）和 `ci.yml` 里的独立 job `sync-gitee`（`needs: [archive]` / `[rolling]`），`continue-on-error: true` 的 step 或 job 级 `continue-on-error`。
- `GITEE_TOKEN` 缺失时直接跳过并写 warning，不让 workflow 变红。

---

## 4. 改动设计

### 4.1 公共脚本

新增 `.github/scripts/sync_gitee_release.sh`（POSIX sh，ubuntu runner 可直接执行）：

- 入参（环境变量）：`GITEE_TOKEN`、`GITEE_REPO`（`AITNR/Yomori`）、`TAG`、`TITLE`、`BODY_FILE`、`PRERELEASE`（`true|false`）、`ASSETS`（空格分隔路径）、`RECREATE`（`true` 时先删同 tag 旧 Release）。
- 流程：
  1. `GITEE_TOKEN` 为空 → 输出 warning 退出 0。
  2. 查 `GET /repos/$GITEE_REPO/releases/tags/$TAG`；存在且 `RECREATE=true` → `DELETE /releases/{id}`；存在且 `RECREATE=false` → 跳过创建，仅补传附件（幂等）。
  3. 不存在 → `POST /repos/$GITEE_REPO/releases`，form：`access_token`、`tag_name`、`name`、`body`、`prerelease`。
  4. 逐个资产 `POST /releases/{id}/attach_files -F file=@$asset`；失败只记 warning 并继续。
  5. 输出汇总到 `$GITHUB_STEP_SUMMARY`。

### 4.2 正式版接入点（`release.yml`）

- `release` job 末尾追加 `sync-gitee` job：

```yaml
  sync-gitee:
    name: 同步到 Gitee
    needs: [build, release]
    if: ${{ !inputs.draft }}
    runs-on: ubuntu-latest
    continue-on-error: true
    steps:
      - uses: actions/checkout@v4
        with: { fetch-depth: 0 }
      - uses: actions/download-artifact@v4
        with:
          name: ${{ needs.build.outputs.artifact_name }}
          path: dist
      - name: 推送代码与 tag 到 Gitee
        env:
          GITEE_TOKEN: ${{ secrets.GITEE_TOKEN }}
        run: |
          git remote add gitee "https://oauth2:${GITEE_TOKEN}@gitee.com/AITNR/Yomori.git"
          git push gitee HEAD:refs/heads/main --tags
      - name: 创建 Gitee Release 并上传附件
        env:
          GITEE_TOKEN: ${{ secrets.GITEE_TOKEN }}
          TAG: v${{ needs.build.outputs.version }}
          ZIP: ${{ needs.build.outputs.zip_name }}
          SETUP: ${{ needs.build.outputs.setup_name }}
        run: bash .github/scripts/sync_gitee_release.sh
```

- **发布说明传递**：`release` job 生成的 `notes.md` 目前只在 job 内存在。新增一步 `actions/upload-artifact@v4`（name `release-notes`），`sync-gitee` 里下载后作为 `BODY_FILE`。
- tag 推送：`release.yml` 里 `gh release create` 已经建了 tag，`actions/checkout` 需要 `fetch-depth: 0` 才能拿到；若拿不到，改为 `git tag "v$VER" "$GITHUB_SHA"` 后再推。

### 4.3 测试版接入点（`ci.yml`）

- `archive` job 的 `gh release create` 成功后，新增 `sync-gitee-archive` job（`needs: archive`，`if` 与 `archive` 相同，`continue-on-error: true`）：
  - 不推 tag（Gitee 不承载 CI tag），只用 `archive.outputs.tag` 作为 `tag_name` 创建 Gitee Release；若 Gitee 拒绝不存在的 tag，则 `target_commitish` 传 `$GITHUB_SHA` 兜底并在实施时实测确认。
  - `RECREATE=true`（同 tag 重跑先删）。
- `rolling` job 成功后，新增 `sync-gitee-rolling` job（`needs: rolling`，`if` 同 `rolling`）：
  - `TAG=test-build`、`RECREATE=true`、`PRERELEASE=true`。
- `ci.yml` 里 notes 也是 job 内生成，同样用 artifact 传递或同步 job 内重写一段相同文案。**决策：由各 job 上传 `notes.md` 为 artifact，sync 脚本用 `BODY_FILE` 读取。**

---

## 5. 边界与异常

| 场景 | 处理 |
|---|---|
| `GITEE_TOKEN` 未配置或失效 | 输出 warning，跳过同步，退出 0，GitHub 发布不受影响 |
| Gitee API 限流 / 5xx | 脚本内对 `POST releases` 与附件上传各重试 2 次（间隔 5s），仍失败则 warning 退出 0 |
| 附件超限 | 该附件记 warning 并跳过，其余继续；Release body 追加提示 |
| tag 已存在（幂等重跑） | `RECREATE=false` 时复用已有 Release，只补传缺失附件 |
| 草稿正式版 | 不触发同步 |
| fork PR | `ci.yml` 现有 `if` 已排除外部 fork 的 archive，sync 沿用同一条件 |
| Gitee 仓库私有 | 所有 API 请求带 `access_token`；用户下载需登录 Gitee，属预期 |
| 并发 | 现有 `release.yml` 已有 `concurrency: release`；Gitee 侧无需额外锁 |

---

## 6. 验证方法

1. **本地静态检查**：`bash -n .github/scripts/sync_gitee_release.sh`；用 `actionlint`（若可用）或人工核对 YAML 缩进与 `needs`。
2. **正式版冒烟**：`release.yml` 手动发一个测试版本号（如 `v0.0.1-gitee-test`），观察 `sync-gitee` job 日志：Release 创建、两个附件上传、tag 推送。
3. **Gitee 侧核对**：`GET /repos/AITNR/Yomori/releases/tags/v0.0.1-gitee-test` 返回 `prerelease` 与附件列表；页面可下载两个附件且大小与 GitHub 一致（可用 SHA-256 对比）。
4. **测试版冒烟**：向 `main` 推一次提交，观察 `sync-gitee-archive` 与 `sync-gitee-rolling`；Gitee 上出现 `build-N` 与 `test-build`。
5. **失败隔离**：临时把 `GITEE_TOKEN` 置空（或本地脚本 dry-run）确认脚本 warning 退出 0，GitHub Release 仍成功。
6. **凭据不泄露**：检查 workflow 日志与 `git remote -v` 输出中不出现 token；使用 `oauth2:$TOKEN` 形式时注意 GitHub Actions 会自动 mask secret。

---

## 7. 验收标准

- GitHub 正式发布成功后，Gitee 出现同 tag、同名称、同说明的 Release，且安装版与绿色版附件可下载。
- GitHub `main` push 的测试版同步后，Gitee 出现 `build-N` 与滚动 `test-build` Release，附件可下载。
- 任一 Gitee 接口失败时，GitHub 的 Release 与 MirrorChyan 触发不受影响，Actions 中能看到具体失败原因。
- 仓库内不出现明文 token；`GITEE_TOKEN` 仅通过 Secret 注入。

---

## 8. 待确认事项

1. Gitee 是否接受指向不存在 tag 的 Release（决定测试版固定归档 `build-N` 是否需要在 Gitee 补建 tag）。
2. Gitee 仓库当前是公开还是私有（影响下载是否需要登录）。
3. 测试版是否需要把 `pr-N-M` 归档也同步，还是只同步 `build-N` 与 `test-build`。
