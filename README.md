# 免登录卫星影像预览 (`remote.imagery.preview`)

免登录实时浏览与主图投射多时相公共卫星影像（Sentinel-2 L2A、Landsat、Esri Wayback 历史高分、哥白尼 EOX 2017–2025 年度无云及可选密钥哥白尼官方 CDSE），纯托管 .NET 10，零原生库、零第三方依赖。

---

## 核心特性

- **五大影像源（4 个开箱免登录 + 1 个可选密钥哥白尼官方 CDSE）**：
  | 数据源 | 分辨率 / 范围 | 登录与密钥 | 主图流式底图 & 特色 |
  |---|---|---|---|
  | **Esri Wayback (高分历史)** | 亚米级 · 2014 至今 | 免登录 | 实时 WMTS 瓦片流、支持锁定期次防漂移、按属性日期或图层年份自动匹配 |
  | **哥白尼 S2 年度无云 (EOX)** | 10 m · 2017–2025 年度 | 免登录 | 全球预切片无云无雪底图，按图层年份（如 `2017年`/`2021年`/`2025年`）秒切 |
  | **Sentinel-2 L2A (10m)** | 10 m · 微软 Planetary Computer | 免登录 | 默认「★ 多景无缝镶嵌」流式瓦片（消除单景截断与黑边），支持 6 套波段预设与单景切换 |
  | **Landsat C2 L2 (30m)** | 30 m · 40 余年存档 | 免登录 | 默认多景无缝流式镶嵌 + 6 套波段预设 + 单景下拉切换 |
  | **哥白尼 CDSE (官方 S2 · 密钥)** | 10 m · 官方 Process API | 可选 OAuth2 | 留空不影响免登录使用；填入免费 OAuth 凭据即直连 `leastCC` 6 套内置 Evalscript |
- **主图底图实时替换 & 投影画布零裂缝重采样**：
  - 适配 GeoPreviewer 5.0.0+（API 1.1）`IMapExtensions.RegisterBasemap`，默认开启主图实时底图替换（未加载影像前零绘制不涂白，取消勾选即注销恢复宿主底图）。
  - 内置纯 C# 椭球正反算与后台线程重采样合成器（`ProjectedBasemapResampler`），在 `Albers`、`Lambert Conformal Conic`、`UTM`、`高斯克吕格` 等投影主画布上实现无楔形裂缝贴合，并具备 7 秒有界短冷却负缓存，弱网/限流瞬态失败后自动重试自愈。
  - **CDSE 流式瓦片诊断与状态栏联动（v0.0.10）**：针对哥白尼 CDSE 主图流式瓦片提供严格脱敏的结构化失败分类（鉴权失败、429 限流、5xx 服务异常、超时/网络异常、无效瓦片响应），连续受阻达阈值时在面板状态栏按节流窗口提示原因，并在恢复或切换数据源时自动清理。
- **稀疏 FileGDB 与 GeoPreviewer 5.0.3 Z/M 几何兼容（v0.0.10）**：
  - 支持稀疏表号 FileGDB（`tableId` `0..256` 无早退探测与显式 `layer` 重试）及 GeoPreviewer `5.0.3` 三维/四维 Z/M 坐标与 6 元素空间范围解析。
- **按源自适应时相选择器（v0.0.9）**：
  - 提供统一「时间范围」预设下拉（近 30 天 / 近 3 个月 / 近 6 个月 / 近 1 年 / 全部存档 / 按年份生长季 5–10 月 / 按年份全年 / 自定义日期…），并按数据源自动限定可选年份范围；
  - 选择 **哥白尼 S2 年度无云 (EOX)** 时直接切换为目标年份下拉（`2025`→`2017`）秒切年度；仅在选择「自定义日期…」时展开双 `CalendarDatePicker` 日历控件，内置 `开始日期 <= 结束日期` 校验。
- **全源智能年份 / 日期联动**：
  - 自动识别选中要素日期字段、同层前缀兄弟要素日期（如 `*_box` 自动查 `*_center`）或图层名年份（如 `2025年_xxx`，自动排除 `CGCS2000` 坐标系字样），并自动同步更新面板时间范围控件显示；
  - 纯年份图层对哨兵/Landsat 自动限定到无雪生长季（`5/1–10/15`），避免误中冬季积雪。
- **矢量轮廓叠加 & GeoTIFF 导出**：
  - 左侧预览图支持叠加选中要素空心轮廓与可调米制中心靶框（如 50 m），支持大窗高清查看、干净 GeoTIFF（不含叠加线）导出与 XYZ 链接复制。
- **纯托管沙箱安全**：
  - `.NET 10` 纯托管实现，**0 原生 P/Invoke、0 第三方 DLL、0 Python 运行时依赖**。

---

## 安装方式

适用 **GeoPreviewer 5.0.0+**（`hostApiVersion >= 1.1`）。

### 方式一：通过扩展超市安装（推荐）
在 GeoPreviewer 5 打开 **扩展超市（GeoMarket）**，搜索「免登录卫星影像预览」或 `remote.imagery.preview`，点击安装并按提示完成授权启用，重启应用即可在左侧停靠栏打开 **「卫星影像」** 面板。

### 方式二：从 GitHub Release 手动安装
从 [Releases](https://github.com/aduhappy/GPPlugins-RemoteImageryPreview/releases/latest) 下载 `remote.imagery.preview-0.0.10.gpplugin` 与 `SHA256SUMS`，核对文件 SHA-256 后：
- **桌面安装**：双击 `.gpplugin` 或拖入 GeoPreviewer 5 主窗口，确认权限后勾选启用并重启；
- **命令行安装**（先关闭 GeoPreviewer 5，在管理员 PowerShell 中运行）：

```powershell
$gpCli = 'C:\Program Files\GeoPreviewer\app\GeoPreviewer.Mcp.exe'
$pkg   = '.\remote.imagery.preview-0.0.10.gpplugin'

Get-FileHash $pkg -Algorithm SHA256
$info = & $gpCli --plugin validate $pkg | ConvertFrom-Json
$info.digest
$info.manifest.permissions

& $gpCli --plugin install $pkg
& $gpCli --plugin enable remote.imagery.preview $info.digest --trust-managed
& $gpCli --plugin list
```

---

## 可选：配置哥白尼官方 CDSE 凭据

默认 4 个影像源完全免登录。如需启用 **「哥白尼 CDSE (官方 S2 · 密钥)」**：
1. 登录 [Copernicus Data Space Dashboard](https://shapps.dataspace.copernicus.eu/dashboard/#/account/settings) 免费创建一组 OAuth Client（`Client ID` 与 `Client Secret`）；
2. 在插件面板切换到「哥白尼 CDSE」后直接填入并点击 **「保存并验证」**（仅保存在本机插件私有数据目录 `cdse_credentials.json`，界面掩码显示且不写入日志/导出文件），也可通过系统环境变量 `CDSE_CLIENT_ID` 与 `CDSE_CLIENT_SECRET` 注入；
3. **安全说明（v0.0.9 起）**：遵循 GeoPreviewer SDK「插件设置以明文保存，勿用于密钥或密码」规范，CDSE 凭据不再出现在 GeoPreviewer 明文扩展设置页（`plugin.json`）中；旧版本宿主配置里若仍残留旧设置项，插件会保持向下兼容且不崩溃，建议迁移至面板私有文件 `cdse_credentials.json` 或环境变量。

---

## 最小权限清单（11 项）

| 权限 | 用途 |
|---|---|
| `managed.run` | 运行 `.NET 10` 托管 Avalonia 面板 |
| `layers.read` | 读取当前图层名称、类型、要素数与路径 |
| `selection.read` | 读取选中要素 ID 与属性 |
| `layer.schema` | 读取图层空间范围、坐标系与多子图层 `tableId` |
| `table.query` | 查询同前缀兄弟要素实拍日期属性 |
| `geometry.source` | 读取选中要素几何以计算 ROI 与叠加空心轮廓 |
| `geometry.transformBatch` | 将投影坐标范围与轮廓转换至 `EPSG:4326` |
| `viewport.get` | 读取主图实时视口范围/坐标系并订阅视口变化 |
| `basemap.list` | 读取宿主已配置底图列表用于年份联动 |
| `basemap.set` | 在匹配到对应年份底图时自动切换 |
| `map.customBasemap` | 注册实时流式卫星影像主图自定义底图 |

---

## 从源码构建与测试

需要 `.NET 10 SDK` 与已安装的 `GeoPreviewer 5.0.0+`：

```powershell
dotnet build RemoteImageryPreview.sln -c Release -p:GeoPreviewerRoot="C:\Program Files\GeoPreviewer"
```

离线单元测试（包含投影正反算、Albers 零裂缝重采样、EOX/Planetary Computer/CDSE Mock、0 P/Invoke 反射守卫）：

```powershell
& "$env:TEMP\gp-plugins-build\bin\RemoteImageryPreview.Tests\release\RemoteImageryPreview.Tests.exe" --unit-only
```

---

## 数据源致谢与许可

- **Sentinel-2 cloudless** — https://s2maps.eu by EOX IT Services GmbH (Contains modified Copernicus Sentinel data 2017–2025)，免费非商业/科研使用，使用时请保留署名。
- **Microsoft Planetary Computer** — STAC & TiTiler public API (`sentinel-2-l2a`, `landsat-c2-l2`).
- **Esri World Imagery Wayback** — ArcGIS Online public historical imagery tiles.
- **Copernicus Data Space Ecosystem (CDSE)** — Official ESA Sentinel-2 L2A Process API (user-supplied optional OAuth2 credentials).
- 本插件源码基于 [MIT License](LICENSE) 开源。
