# vnforge-psb-emote

VNForge 外部 Bridge 解码插件（ID：`psb-emote`，Bridge API `v1.0`），基于 FreeMote 与 AssetsTools.NET 实现 `.psb` / `.pimg` / `.mmo` 及 Unity 资源内嵌 PSB 的解析、图层合成与表情矩形差分提取

## 安装与使用

1. 从 [Releases](https://github.com/KaffuAlcaid/vnforge-psb-emote/releases) 下载 `psb-emote-v0.1.4.zip`（已发布版本也可在 VNForge「插件市场」搜索安装）
2. 打开 VNForge 顶栏「插件 → 已安装 → 从本地 ZIP 安装」选中压缩包并启用
3. 在工作台选择「立绘」或「CG」，将包含 `.psb` / `.pimg` / `.mmo` 或 Unity 资源（`AssetBundle` / `.assets`）的目录直接拖入 VNForge 工作台即可加载

立绘模式识别角色目录和服装名，CG 模式识别事件目录与事件编号。缺乏命名证据时检查背景层或横向画幅，整个输入没有目标类别时才回退。分层事件按事件编号归组，幼年服装保留在同一角色下

## 支持输入格式

| 输入类型 | 处理方式 | 约束与限制 |
| --- | --- | --- |
| **PSB v2–v4 / MDF** | 解析对象树、`object/motion/layer` 与 `objectChildren/layerChildren` 坐标、父子变换及时间线，支持内嵌位图与同目录 `*_tex###.png` 外置图集 | 不支持未知加密密钥数据。单个 PSB 上限 256 MiB |
| **PIMG** | 按 `layer_id` 关联图层资源，还原画布尺寸、坐标、可见性、透明度与分组，图像支持 PNG 与未加密 TLG | 特殊混合模式回退常规合成 |
| **Unity 资源（UnityFS / `.assets`）** | 扫描 `TextAsset` 字节与 `AssetBundle` / `ResourceManager` 的 `m_Container` 完整路径，按同目录路径配对 `Texture2D` 并区分角色与服装 | 省略类型树的资源由内嵌类型数据库读取。超大 LZMA 整包建议先拆出再打开 |

## 渲染与差分规则

- **内置 CPU 渲染（默认，无需系统环境与显卡）**：基于自包含 .NET 10 裁切图集并按原点、父子变换、深度与透明度合成。存在多表情状态时计算 RGBA 四通道差异包围盒：变化区域低于面积阈值则裁切为「身体底图 + 局部替换块（`replace=true`）」，超阈或关闭拆分时保留完整帧
- **空关键帧**：当前层没有可绘制内容时，子层继续使用上级坐标，按自己的关键帧决定是否显示。腿部、手势和配件各自切换，已经结束的图像不会残留
- **表情与动作**：使用模型的命名表情预设，保留可见状态不同的关键帧。根据实际像素将局部变化与全身变化分组，局部组取共同变化框，整帧组在「状态」内切换。相同像素只保留一个选项。单一可见状态只输出一张图
- **遮罩与混合**：支持翻转、旋转、缩放和斜切的选择性继承，按引用源的透明度裁切部件，并计算普通、加算、减算、正片叠底和滤色。CG 中与完整画面匹配的黑色取景框按透明开口裁切。动态网格及物理使用静态关键帧近似，不会自动改成散件
- **可选外置渲染驱动**：支持在插件设置中指定含 `FreeMote.NET.dll`（带 `RenderToBuffer` 接口）与对应 `emotedriver.dll` 的本地 x64 目录，由 `.NET Framework 4.8` 进程通过 Direct3D 9 采样原生时间线（本仓库与发布包均不附带商业驱动 DLL）

## 插件设置与运行参数

| 配置 / 参数 | 默认值 | 说明 |
| --- | --- | --- |
| `split_faces` | `true` | 开启后提取表情共同变化区域，输出身体底图 + 局部替换块 |
| `export_raw_parts` | `false` | 仅勾选后导出 Motion/MMO 源部件供手动拼装，默认使用烘焙画布 |
| `max_diff_percent` | `50` | 允许裁成局部替换块的最大画布面积百分比（`1`–`100`），超出时保留完整帧 |
| `driver_directory` | 空 | 可选外部 `FreeMote.NET.dll` + `emotedriver.dll` x64 目录，留空使用内置 CPU 渲染 |
| `timeline` | 空 | 留空采样全部状态，填入完整时间线名称时仅对比默认状态与该时间线 |
| `entry.timeout` | `600` 秒 | 单次提取超时预算（探测阶段上限 `11.5` 秒） |

> [!TIP]
> 若从旧版本升级后仍看到缺腿或裙摆遮挡的旧图，请清除对应项目中本插件的立绘缓存后重新打开游戏目录。VNForge v1 的缓存指纹不含插件版本
>
> 从 0.1.1 升级后，确认当前设置含“导出原始部件图层”且未勾选。VNForge 对单文件仅按所选文件计算缓存指纹。若需修改同目录的外部 `*_tex###.png` 图集，建议直接拖入模型所在的文件夹以避免命中旧缓存

## 本地构建与验收

环境要求：Windows x64、.NET 10 SDK、.NET Framework 4.8 `csc.exe`、Python 3.13

```powershell
# 依赖安装（仅 MDK 校验打包需要）
py -3.13 -m pip install PySide6-Essentials Pillow numpy

# 编译自包含 win-x64 主程序并用 VNForge MDK 校验打包
py -3.13 -B scripts/build_dist.py --vnforge E:\Project\VNForge
```

产物输出位置：
- `dist/psb-emote-v0.1.4.zip`：可分发的标准插件包（含统一 ZIP 时间戳与 SHA-256 校验输出）
- `dist/manifests/psb-emote.json`：可直接提交给 [VNForge-registry](https://github.com/KaffuAlcaid/VNForge-registry) 的注册表记录

## 目录结构

| 路径 | 用途 |
| --- | --- |
| `src/` | Bridge CLI、PSB/PIMG/Unity 解析、CPU 合成与差分切分源码 |
| `driver/` | 可选 `.NET Framework 4.8` 外置 E-mote 驱动工作进程 |
| `scripts/build_dist.py` | 自动校验 FreeMote 摘要、编译并调用 VNForge MDK 打包 |
| `licenses/` | 上游组件许可证原文与第三方声明 |

## 许可证与上游致谢

- 本插件基于 FreeMote 分发要求采用 [CC BY-NC-SA 4.0](LICENSE)（禁止商业用途，衍生作品需采用相同许可共享）
- 感谢 [UlyssesWu/FreeMote](https://github.com/UlyssesWu/FreeMote)（v4.9.0，CC BY-NC-SA 4.0）、AssetsTools.NET、AssetRipper.TextureDecoder、SharpZipLib 与 UnityPy 类型数据库。商业 E-mote 运行时与游戏素材均不在本仓库及发行包内
