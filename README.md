# SS — Super Search 2.0

一款本地优先的搜索 / 侦查工具。抓取 Bing 结果，用 Python 与 C# 双引擎做本地相关性排序，可选接 AI 精筛，最终输出高相关度结果。

---

## 产品介绍

SS（Super Search）现在的处理链路：

```
用户输入关键词
    │
    ▼
Bing 抓取（并行分页 · 连接池 · HTTP/2 · 本地缓存）
    │
    ▼
URL 归一化 + 去重
    │
    ▼
本地排序（Python BM25 常驻引擎；不可用时自动回退 C# Ranker）
    │
    ▼
可选 AI 精筛（Python urllib 直连，或 C# AiClient 回退）
    │
    ▼
结果卡片 / 详情 / 收藏 / 摘要 / 导出
```

### 2.0 的核心变化

| 方向 | 变化 |
|---|---|
| 引擎 | 重写抓取与解析：不再用正则扫 HTML，改为 Span 直接切片；多页并行请求；SocketsHttpHandler 连接池 + HTTP/2；带 TTL 的 LRU 缓存；自适应重试 |
| 速度 | 单页搜索常在 0.5–0.8 秒内完成；命中缓存时接近瞬时；排序约 10–100 ms |
| 排序 | 引入 BM25、CJK bigram、域名权重、垃圾站惩罚、时效与语言加成 |
| AI 引擎 | 新增 Python 引擎（仅标准库）：BM25 排序、抽取式摘要、远端大模型精筛；常驻进程，JSON-RPC 通信 |
| UI | 全新三栏布局：资料库（历史 / 收藏）+ 结果列表 + 详情面板，自绘标题栏与卡片 |
| 主题 | 深色 / 浅色 / 跟随系统，Ctrl+T 即时切换，DWM 窗口圆角 |
| 功能 | 搜索历史、收藏夹、导出 Markdown / JSON / CSV、复制全部、三种排序、AI 摘要、Toast 提示、CLI 模式 |

---

## 环境要求

| 依赖 | 版本 | 说明 |
|---|---|---|
| Windows | 10 / 11 | WPF 桌面应用 |
| .NET SDK / Runtime | 11.0.1 | 项目已用 `RuntimeFrameworkVersion` 锁定 11.0.1 |
| Python（可选） | 3.9+ | 仅用标准库；未安装时自动使用 C# 引擎 |

.NET 11.0.1 的声明方式（见 `SS(Super Search).csproj`）：

```xml
<TargetFramework>net11.0-windows</TargetFramework>
<RuntimeFrameworkVersion>11.0.1</RuntimeFrameworkVersion>
```

---

## 启动方式

### 方式一：直接运行（已编译）

```
bin\Release\net11.0-windows\SS(Super Search).exe
```

### 方式二：从源码构建

```powershell
dotnet build -c Release
dotnet run -c Release
```

### 首次启动

首次运行会打开设置窗口，可以配置：

- **外观**：深色 / 浅色 / 跟随系统
- **搜索**：默认条数、抓取页数、缓存秒数、去重、过滤垃圾站
- **Python AI 引擎**：默认开启，留空路径即自动探测
- **AI 接入**（可选）：兼容 OpenAI 的接口地址、Key、模型

不配置 AI 也能完整使用，点“只用本地算法”即可。

---

## 使用说明

### 主界面

- **搜索框**：输入关键词，回车或点“搜索”
- **AI 精筛**：是否让大模型二次过滤（未配置 AI 时禁用）
- **去重**：按归一化 URL 与标题去重
- **过滤垃圾站**：过滤内容农场、聚合站等低质量域名
- **条数 / 站点**：结果数量与 `site:` 限定
- **相关度 / 标题 / 域名**：循环切换排序方式
- **资料库**：左栏查看历史与收藏，点击历史即重新搜索，点击收藏直接打开
- **详情面板**：选中结果查看完整信息，可打开、复制、收藏、生成摘要
- **导出**：Markdown / JSON / CSV 三种格式

### 快捷键

| 快捷键 | 功能 |
|---|---|
| `Enter` | 执行搜索 |
| `Esc` | 取消当前搜索 |
| `Ctrl + F` / `Ctrl + L` | 聚焦搜索框 |
| `Ctrl + T` | 切换主题 |
| `Ctrl + D` | 收藏 / 取消收藏选中结果 |
| `Ctrl + E` | 导出结果 |
| `F5` | 重跑当前关键词 |
| 双击结果 | 在浏览器中打开 |

---

## CLI 模式

桌面程序同样支持命令行调用（输出可重定向，适合脚本）：

```powershell
# 普通输出
"SS(Super Search).exe" --cli -n 8 "dotnet 11 performance"

# JSON 输出
"SS(Super Search).exe" --cli -n 8 -json "dotnet 11 performance"

# 站点限定
"SS(Super Search).exe" --cli -site github.com "asyncio"

# 交互模式
"SS(Super Search).exe" --cli
```

参数：`-n 数量`、`-site 域名`、`-noai`、`-json`；交互模式下支持 `/config`、`/exit`。

---

## Python AI 引擎

脚本位于 `python/ss_engine.py`，**只使用 Python 标准库**（`json` / `math` / `re` / `sys` / `collections` / `urllib`）。

### 通信方式

C# 以 `--serve` 启动一个常驻进程，双方用 JSON Lines 通信，避免每次搜索重新冷启动解释器：

```json
{"id":1,"cmd":"rank","query":"asyncio 教程","docs":[{"i":0,"t":"标题","u":"https://...","s":"摘要"}],"top":20}
{"ok":true,"order":[0],"scores":[7.7438]}
```

支持的命令：

| 命令 | 作用 |
|---|---|
| `ping` | 握手，返回 Python 版本 |
| `rank` | BM25 + CJK bigram + 域名权重排序，返回顺序与分数 |
| `summarize` | 基于结果的抽取式摘要（词频 + 查询覆盖 + 位置权重） |
| `filter` | 通过 `urllib.request` 调用兼容 OpenAI 的接口做语义精筛 |

### 降级策略

- 未安装 Python / 启动失败 / 超时 → 自动改用 C# `Ranker`
- AI 接口不可用 → 本次与后续搜索改用本地排序，设置里可重连
- 标题栏右侧的引擎胶囊会显示当前实际使用的引擎（绿点 = Python 就绪）

---

## 配置文件

配置位置（按优先级）：

1. `%APPDATA%\SS\config.json`
2. `%LOCALAPPDATA%\SS\config.json`
3. `<程序目录>\SS\config.json`
4. `%TEMP%\SS\config.json`

示例：

```json
{
  "Configured": true,
  "AiEndpoint": "https://api.example.com/v1",
  "AiKey": "sk-xxxxxxxxxxxxxxxx",
  "AiModel": "gpt-4o-mini",
  "DefaultLimit": 10,
  "Theme": "System",
  "UsePythonEngine": true,
  "PythonPath": null,
  "MaxPages": 1,
  "CacheSeconds": 180,
  "FilterJunk": true,
  "Dedupe": true
}
```

历史与收藏保存在同目录的 `library.json`。

> 抓取页数越多，越容易被 Bing 限流；默认 1 页，建议按需调整。

---

## 项目结构

```
SS(Super Search)/
├── App.xaml / App.xaml.cs          # 应用入口、主题初始化、CLI 分发
├── Theme.xaml                      # 控件样式（全部使用 DynamicResource）
├── Themes/
│   ├── Dark.xaml                   # 深色色板
│   └── Light.xaml                  # 浅色色板
├── SS(Super Search).csproj
├── python/
│   └── ss_engine.py                # Python AI 引擎（仅标准库）
├── src/
│   ├── MainWindow.xaml(.cs)        # 主窗口
│   ├── SettingsWindow.xaml(.cs)    # 设置（外观 / 搜索 / Python / AI）
│   ├── ThemeManager.cs             # 主题切换、DWM 圆角
│   ├── Config.cs                   # 配置读写与校验
│   ├── HistoryStore.cs             # 历史 / 收藏持久化
│   ├── ResultRow.cs                # 列表项 ViewModel
│   ├── Cli.cs                      # 命令行模式
│   └── Engine/
│       ├── SearchEngine.cs         # 搜索编排、缓存、降级、统计
│       ├── BingFetcher.cs          # Span 解析、并行分页、重试
│       ├── Ranker.cs               # C# BM25 排序（回退）
│       ├── PythonBridge.cs         # 常驻 Python 进程 RPC
│       ├── AiClient.cs             # OpenAI 兼容客户端（回退）
│       ├── HtmlText.cs             # 去标签 / 实体解码 / 摘要清洗
│       ├── SearchCache.cs          # TTL + LRU 缓存
│       ├── SearchResult.cs
│       └── SearchOptions.cs
└── LICENSE
```

---

## 协议

本作品采用 [知识共享 署名-非商业性使用-相同方式共享 4.0 国际许可协议](https://creativecommons.org/licenses/by-nc-sa/4.0/) 进行许可。

- **署名（BY）**：必须标明原作者，保留版权声明
- **非商业（NC）**：禁止用于商业盈利目的
- **相同方式共享（SA）**：衍生作品必须以相同协议发布
- 允许修改、二创、分发

完整协议文本见 [LICENSE](./LICENSE)。

---

## 开发者

- **MarkSkecher** — UI 开发者、底层逻辑开发者、主要维护者
- **Techkid-sky** — UI 开发者、维护者

---

## 免责声明

本软件按“原样”提供，不附带任何明示或暗示的担保。使用本软件产生的一切后果由使用者自行承担。
