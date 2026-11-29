# EasiCamera 输入预测移植

纯deepseek的工作

EasiNote5C 的笔迹输入预测（Ink Prediction）搬到 **EasiCamera 2.0.10.4023**：

- 固定预测时长，不移植任何 UI / 板级设置；提供 **60 / 120 / 160 ms** 三个预编译版本；
- 鼠标、触摸、压感笔三条输入全部覆盖；
- 只做渲染增强：预测层是临时挂上去的视觉，任何异常都被吞掉，不影响正常书写；
- 不改宿主程序逻辑，只在 `Cvte.Paint.Shell.dll` 里插几行 IL 调用本程序集。


## 开始

### 1. 准备文件

- `lib/libinkprediction-csharp.dll`、`lib/inkprediction_win_pinvoke.dll`
  ← 从 `EasiNote5C` 获取
- 本机安装 `EasiCamera_2.0.10.4023`

### 2. 编译

```bash
cd src
dotnet build -c Release                        # 默认 120ms
dotnet build -c Release -p:PredictDurationMs=60   # 指定时长（60 / 120 / 160）
```
其他安装路径：
```bash
dotnet build -c Release -p:EasiCameraMain="D:\...\EasiCamera_2.0.10.4023\Main"
```

一次生成 `dist/` 三个版本：双击 `build-dist.cmd`。

### 3. 打补丁

[docs/patch-guide.md](docs/patch-guide.md) 


## 原理

EasiCamera 的实时笔迹只有一条链路，鼠标、触摸、压感笔都走它：

```
PenMode → DynamicInk.AppendPoints → SoftPenDynamicInk
```

| 作用 | 注入点 |
|---|---|
| 每包点算一次预测并画出来 | `DynamicInkPredictor.OnAppendPoints`（IL 补丁 A） |
| 落笔定稿，松手不回缩 | `DynamicInkPredictor.ClearPredictVisual`（IL 补丁 B） |

另一条 `InkCanvas → DynamicRenderer.RenderPackets → InkStrokeTipBuilder` 链（`HardPenBoardWritingMode`）
实测不会被触发，因此**不需要**改 `GetInkStrokeTipBuilder`，相关实现也已删除。

预测点不进入 `DynamicInk.Points`，所以书写过程中不影响橡皮与选区；抬笔时预测层会被
`AsStatic` 一起并进最终笔迹，所见即所得。

## 预编译产物

`dist/` 由 `build-dist.cmd` 生成（构建产物不随仓库分发，GitHub Release 里另附打包好的 zip）。
三个版本的文件名相同，**按需选一个**覆盖到 `Main\`：

| 版本 | 预测时长 | 手感 |
|---|---|---|
| `dist/60ms/Cvte.Paint.InkPredictor.dll` | 60 ms | 尾巴短、稳，跟手快但补的距离少 |
| `dist/120ms/Cvte.Paint.InkPredictor.dll` | 120 ms | 默认，与 EasiNote5C 一致 |
| `dist/160ms/Cvte.Paint.InkPredictor.dll` | 160 ms | 尾巴长，慢笔也能看出预测，快写时略"超前" |

切换版本只需要换 DLL，**IL 补丁不用重打**（两处补丁的签名与版本无关）。
文件里有 `PredictDurationMs` 元数据，dnSpy 打开可确认手上这份是哪个。


## 已知限制
- 预测长度直接来自原生预测器的外推（速度 × 预测时长），**快慢切换时尾巴长度会跳变**，
  目前没有做时间维平滑；
- 若设备走 `CameraHardwareAccelaratedWritingMode`（MCU 硬件直绘），软件层拿不到点流，
  任何软件预测都无效；
- 抬笔后笔迹会包含最后一帧的预测段，长度比手画略长一点。

## 声明

仅用于学习与研究。本仓库不含任何第三方二进制（希沃的 DLL 需自行准备）。
因修改程序文件造成的一切后果由使用者承担。
