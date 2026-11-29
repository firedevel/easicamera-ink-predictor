# 打补丁（dnSpy）

目标文件：`<EasiCamera 安装目录>\Main\Cvte.Paint.Shell.dll`。**先备份原件**。

## 1. 拷贝 DLL

把下面 3 个文件放到 `Main\`（与 `Cvte.Paint.Shell.dll` 同目录）：

```
Cvte.Paint.InkPredictor.dll        ← dist\60ms / 120ms / 160ms 里选一个
libinkprediction-csharp.dll        ← 从 EasiNote5C\Main\ 复制
inkprediction_win_pinvoke.dll      ← 从 EasiNote5C\Main\ 复制
```

两个预测库必须是 **x86** 版本。

## 2. 添加程序集引用

dnSpy 打开 `Cvte.Paint.Shell.dll` → 左侧树「程序集引用」节点（或模块节点右键）
→ **添加程序集引用** → 选 `Main\Cvte.Paint.InkPredictor.dll`。

不做这步，下面两条 `call` 找不到目标程序集，改 IL 时选不到方法。

## 3. 补丁 A：每包点算一次预测

`Cvte.Paint.Inks.DynamicInk` → `AppendPoints(StylusPoint[])` → 右键 **编辑 IL 指令**，
在第一条指令**之前插入** 3 行（不要删原有指令）：

```
ldarg.0
ldarg.1
call System.Void [Cvte.Paint.InkPredictor]Cvte.Paint.Ink.InkPredictors.DynamicInkPredictor::OnAppendPoints(System.Object,System.Object)
```

## 4. 补丁 B：落笔定稿

`Cvte.Paint.Inks.SegmentedRenderingDynamicInk` → `AsStatic()` → **编辑 IL 指令**，
开头插入 2 行：

```
ldarg.0
call System.Void [Cvte.Paint.InkPredictor]Cvte.Paint.Ink.InkPredictors.DynamicInkPredictor::ClearPredictVisual(System.Object)
```

作用：抬笔时不摘掉预测层，让它跟着并进最终笔迹，松手不回缩。

## 5. 保存

**文件 → 保存模块**（保存全部，不用另存），重启 EasiCamera。

## 回滚

把备份的 `Cvte.Paint.Shell.dll` 拷回去，删掉 `Main\` 里的
`Cvte.Paint.InkPredictor.dll` 及两个预测库。
