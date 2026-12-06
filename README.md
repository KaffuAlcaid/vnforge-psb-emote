# E-mote / PSB 立绘解码器

VNForge Bridge decoder v1，插件 ID `psb-emote`，版本 0.1.1。将 `psb-emote-v0.1.1.zip` 交给 VNForge 的本地插件安装器。内置渲染在 Windows x64 上离线工作，使用自包含 .NET 10，不依赖系统 Python、显卡或游戏驱动。

| 输入 | 内置处理 |
| --- | --- |
| PSB v2 至 v4，含 zlib MDF 外壳 | FreeMote 读取对象树、资源和索引。Motion 的 `object/motion/layer`、MMO 的 `objectChildren/layerChildren` 提供坐标、父子关系与时间线。支持内嵌位图和同目录的 `模型名_tex000.png` 等外置图集。 |
| PIMG | 以 `layer_id` 关联嵌入资源，保留画布尺寸、图层坐标、可见性、不透明度和分组。普通 PNG 和 FreeMote 可读取的 TLG 可作为层图像。 |
| UnityFS、Unity serialized .assets、散件目录 | 按对象表检查 TextAsset 的脚本字节；识别容器内独立 PSB 条目。通过 AssetBundle 或 ResourceManager 的完整路径和对象引用关联 Texture2D，优先使用模型同目录的图集。角色目录、服装和姿态分别保留；路径没有角色信息时使用模型名。省略类型树的资源由随包内嵌的 Unity 类型数据库读取。支持压缩块、内嵌纹理和可定位的资源流。不根据包名猜测命中。 |

内置管线先裁出每个图集部件，再根据纹理原点、帧原点、父级变换、图层深度和透明度合成。在同一画布上枚举根姿态、动作关键帧和命名时间线，用四个 RGBA 通道比较每帧与默认帧，取所有变化像素的共同包围矩形。只有矩形足够小时才生成身体底图和局部替换块。关闭拆分或超过阈值时，各状态保留为完整图像。替换块可以清除原图中已经消失的像素。变化区域可能是手或衣服，插件不会根据位置猜测人脸。

网格变形、选择性仿射继承、运行时遮罩等无法由当前 CPU 管线完整重现时，输出可编辑的**源部件图层**，保留图集裁剪、关键帧位置和分组，并在日志中说明限制。这些图层适合重新组合，不代表游戏运行时最终画面。内置渲染按静态关键状态采样，不模拟连续物理、随机眨眼或语音口型。只有游戏所用的编译格式、纹理编码和运行时相容，才可能重现该游戏的全部效果。当前不支持任意密钥加密的数据、跨任意 Unity 包的引用搜索、PIMG 特殊混合或带隔离透明度的文件夹。

可选渲染设置接受作者自己提供的 x64 驱动目录，其中应同时包含 `FreeMote.NET.dll`（有 `RenderToBuffer` 的版本）和与之匹配的 `emotedriver.dll`。该模式在独立的 .NET Framework 4.8 工作进程中使用 Direct3D 9，先将外部图集关联回 PSB，再采样驱动时间线。插件不附带这两个 DLL；`emoteplayer.dll` 不是此接口的替代品。外置模式需要可创建 Direct3D 9 HAL 的桌面会话，设备不可用时会报告原因并停止，不会生成空白结果。清空驱动目录即可返回内置管线。可在设置中填写一个完整时间线名称来限制采样。

**外置图集与缓存。** VNForge v1 对单文件输入只记录所选文件的元数据。若会替换外置图集，应选择包含模型和图集的小目录；仅选择 PSB 时，替换旁边的 PNG 不会让宿主缓存自动失效。大型目录的宿主指纹也有抽样上限。Bridge 的探测预算为 11.5 秒，单个 PSB 数据上限为 256 MiB，超大整包 LZMA 建议先解包。宿主提取超时为 240 秒。

构建和验收（源码仓库根目录）：

```powershell
py -3.13 -m pip install PySide6-Essentials Pillow numpy
py -3.13 scripts/build_dist.py --vnforge E:\Project\VNForge
py -3.13 -m pip install jsonschema UnityPy==1.25.2
py -3.13 tests/accept.py --vnforge E:\Project\VNForge
```

构建需要 .NET 10 SDK、Windows .NET Framework 4.8 自带的 x64 C# 编译器和 Python 3.13。构建脚本校验上游 FreeMote 4.9.0 ZIP 的 SHA-256，只把用到的托管程序集编入主 EXE。可通过 `--nuget-source` 指定已准备的本地 NuGet 源。插件目录是 `dist/psb-emote/`；若旧目录受另一个 Windows 账户的 ACL 保护，构建脚本会保留它并输出到 `dist/psb-emote-v<版本>/`。MDK 打出的 ZIP 在 `dist/`，本次包的注册表示例在 `dist/manifests/`。发布前用真实仓库地址替换 `YOUR_ACCOUNT`。所有 MDK 命令使用宿主源码的临时副本；测试从最终 ZIP 解包执行，并在结束后删除样本、宿主副本和缓存。

源码分布在 `src/`（Bridge、PSB/Unity 读取、CPU 合成与差分）、`driver/`（可选驱动工作进程）、`tests/`（自行生成的 PSB/PIMG/MMO 与 UnityFS 样本及 MDK 验收）。测试使用独立的 Pillow 预期图逐像素比较。

**许可证。** 本插件采用 CC BY-NC-SA 4.0，见 LICENSE。FreeMote 4.9.0 作者 Ulysses Wu，源自 https://github.com/UlyssesWu/FreeMote/releases/tag/v4.9.0 。其非商业及相同方式共享要求、作者对部分输出的说明和上游第三方声明见 `licenses/FreeMote.txt`；它不是 MIT 组件。Unity 类型数据库取自 UnityPy 固定版本，构建时校验 SHA-256，见 `licenses/UnityPy.txt`。AssetsTools.NET、AssetRipper.TextureDecoder、SharpZipLib、RecyclableMemoryStream 及微软运行库按各自随附条款分发。商业 E-mote 运行时、游戏数据和用真实游戏生成的图像均不在发布包中。
