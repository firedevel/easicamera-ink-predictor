// PredictorSoftPenDynamicInk.cs
// 移植 5C PredictorInkRenderer + SoftPenPredictorInkStrokeTipBuilder 的行为到 EasiCamera 的
// DynamicInk(Adorner) 渲染体系。
//
// 行为模型（用户最终确认版——"预测时的行为与不预测的情况下画指针前面一点点一致"）：
//   - 可见墨迹 = 真实轨迹 + 预测段。笔锋 = 基类同一套逐点 Ratio 阶梯，但**从合成笔尖
//     （预测段末端）往回数 9 个点**：真实点和预测点统一按"到合成笔尖的距离 d"取
//     压力 = raw / RampRatio[d]（d=0..8，d≥9 全宽）。
//   - 预测段长（快写）：整条笔锋落在预测段内，鼠标处全宽；
//     预测段短（慢写）：笔锋自然延伸进真实轨迹末端——与不预测时的原始笔锋完全一致；
//     无预测：笔锋就是基类原本的最后 9 点渐缩（原始行为，零偏差）。
//   - 每帧全量 SET（非乘系数——基类每帧在已回填值上重算，乘法会发散），幂等安全。
//   - 松手提交（AsStatic）：不做任何压力修改。诊断日志证实松手前减速时预测为空，
//     任何额外回填都会破坏已画好的合成笔锋。
//   - 静态墨迹提交时，尾迹点并入最后分段、尾迹视觉移除。原因：AsStatic 按
//     VisualCollection 顺序摊平所有子元素，而尾迹视觉是在笔画早期挂入的——
//     多段笔画（>20 点）时新分段会追加在尾迹之后，摊平点流乱序：
//     分段1末点→尾迹→分段2起点，擦除/重绘（CombinedStroke 二次渲染走摊平路径）
//     时画出两条跳线成三角形。并入后点流顺序恢复正确，擦除行为也与 5C 一致
//     （尾迹随笔画整体被擦除/拆分）。
//
// 基类压力管线（dnSpy 反编译确认）：
//   SoftPenStrokeBuilder.AddPoint：最新点 /Ratio(9)=10，前 8 点 ×Ratio(10-num)/Ratio(9-num)
//   爬升；稳态下距末端 d 的点 = raw/Ratio(9-d)。CreateStroke 会先塞一个 0.5 压力的
//   种子点 → BuildingStroke.Count = raw点数 + 1，回填必须从末端对齐。
//   StrokeVisual.SyncPoints(stroke,count,offset)：count/offset 无用，实现是 visual 的点
//   与 BuildingStroke 从末端对齐全量拷贝。CreateNewVisual 分段时移除旧段末尾 8 点、
//   新段重叠 1 点 → ramp 只会存在于 CurrentStrokeVisual 内。
//   EasiCamera 点批为单点喂入且每个点 isLastPoint=true（诊断日志证实）。
//
// 注意：不要用 DispatcherTimer 做逐帧动画。EasiCamera 是摄像头应用，渲染队列
// 常年被视频帧占用，Render 优先级的定时器会被饿死（第一版踩过的坑）。
using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Input;
using System.Windows.Ink;
using Cvte.Paint.Framework;
using Cvte.Paint.Inks;
using Cvte.Paint.Settings;

namespace EasiCameraPredictor
{
    public sealed class PredictorSoftPenDynamicInk : SoftPenDynamicInk
    {
        private readonly LinearPredictor _predictor = new LinearPredictor();

        // 每个输入点的原始压力（与 OnAppendPoint 1:1），用于精确回填
        private readonly List<float> _rawPressures = new List<float>(256);

        private StrokeVisual _tailVisual;
        private Stroke _tailStroke;
        private StylusPointDescription _pointDescription;
        private bool _tailAttached;
        private float _lastPressure = 0.5f;

        // 尾迹压力下限：低于此值宽度已是发丝级，再小无视觉意义
        private const float MinTailPressure = 0.03f;

        // 基类稳态笔锋阶梯 ramp[d] = Ratio(9-d)：d=0（合成笔尖）到 d=8，d≥9 全宽
        private static readonly float[] RampRatio = { 10f, 6f, 5f, 2.9f, 2.3f, 1.8f, 1.5f, 1.25f, 1f };

        public PredictorSoftPenDynamicInk(UIElement adornedElement, InkBoardSettings state)
            : base(adornedElement, state)
        {
        }

        public PredictorSoftPenDynamicInk(UIElement adornedElement, DrawingAttributes drawingAttributes)
            : base(adornedElement, drawingAttributes)
        {
        }

        protected override void OnAppendPoint(StylusPoint point, bool isLastPoint)
        {
            base.OnAppendPoint(point, isLastPoint);

            if (base.Points.Count > 0)
            {
                _pointDescription = base.Points[0].Description;
            }
            _lastPressure = (float)point.PressureFactor;
            _rawPressures.Add(_lastPressure);
            _predictor.Add(NowMs(), point.X, point.Y);

            // 每帧只算一次预测，真实轨迹与尾迹共用同一"合成笔尖"距离
            List<Point> predicted = _predictor.SampleCount >= 2
                ? _predictor.Predict(_predictor.LastTimeMs)
                : new List<Point>();

            ApplyCombinedTaper(predicted.Count);
            RepaintTail(predicted);
        }

        /// <summary>
        /// 松手提交。书写中每帧已按合成笔尖回填、尾迹已带笔锋，直接提交。
        /// 提交前必须把尾迹点并入最后分段并移除尾迹视觉：AsStatic 按 VisualCollection
        /// 顺序摊平子元素，多段笔画时尾迹视觉夹在中间会打乱点流顺序——擦除/重绘
        /// 走摊平渲染时出现"预测末端↔笔迹前面某点"的两条跳线（三角形）。
        /// 并入后：点流顺序正确、预测轨迹随静态墨迹保留、擦除与 5C 行为一致。
        /// </summary>
        public override Element AsStatic()
        {
            MergeTailIntoLastSegment();
            return base.AsStatic();
        }

        /// <summary>
        /// 尾迹并入最后分段：跳过种子点（与最后真实点重合，且压力按合成笔尖模型
        /// 与该点完全一致），其余预测点追加到 CurrentStrokeVisual 的点集末尾，
        /// 随后移除尾迹视觉。任何失败都宁可丢弃尾迹也不能留下乱序点流。
        /// </summary>
        private void MergeTailIntoLastSegment()
        {
            if (_tailStroke == null || _tailStroke.StylusPoints == null || _tailStroke.StylusPoints.Count < 2)
            {
                ClearTail();
                return;
            }
            var current = base.CurrentStrokeVisual;
            if (current == null || current.Stroke == null || current.Stroke.StylusPoints == null)
            {
                ClearTail();    // 无法安全并入：丢弃尾迹（保留主体正确性优先）
                return;
            }
            StylusPointCollection tailPts = _tailStroke.StylusPoints;
            StylusPointCollection segPts = current.Stroke.StylusPoints;
            for (int i = 1; i < tailPts.Count; i++)     // i=0 是种子点，跳过
            {
                segPts.Add(tailPts[i]);
            }
            ClearTail();
            current.Redraw();
        }

        /// <summary>
        /// 合成笔锋回填：真实轨迹各点按"到合成笔尖（预测末端）的距离 d"取
        /// 压力 = raw / RampRatio[d]（d≥9 全宽）。SET 语义幂等；窗口只覆盖最后
        /// 9 个真实点——离开窗口的点在离开前最后一帧已被 SET 回全宽，无残留。
        /// </summary>
        private void ApplyCombinedTaper(int predictionCount)
        {
            Stroke building = GetBuildingStroke();
            if (building == null)
            {
                return;
            }
            StylusPointCollection bpts = building.StylusPoints;
            int n = bpts.Count;
            // BuildingStroke 含 CreateStroke 的种子点，比 raw 点多 1 个，从末端对齐
            if (n < 1 || _rawPressures.Count != n - 1)
            {
                return;     // 长度不齐（异常路径）宁可不回填，也不能错位写坏墨迹
            }
            // b: building 索引（≥1，0 是种子点）；r: raw 索引；d: 到合成笔尖的逐点距离
            for (int b = n - 1; b >= Math.Max(1, n - RampRatio.Length); b--)
            {
                int r = b - 1;
                int d = (n - 1 - b) + predictionCount;
                StylusPoint sp = bpts[b];
                float p = _rawPressures[r];
                if (d < RampRatio.Length)
                {
                    p /= RampRatio[d];
                    if (p < MinTailPressure)
                    {
                        p = MinTailPressure;
                    }
                }
                sp.PressureFactor = p;
                bpts[b] = sp;
            }
            ResyncCurrentVisual(building);
        }

        private Stroke GetBuildingStroke()
        {
            var builder = base.SoftPenStrokeBuilder;
            return builder != null ? builder.BuildingStroke : null;
        }

        private void ResyncCurrentVisual(Stroke building)
        {
            var current = base.CurrentStrokeVisual;
            if (current != null && current.Stroke != null)
            {
                current.SyncPoints(building, 8, 0);
                // 基类书写中不重渲染（Redraw 只在收笔/分段时调用），回填后的数据
                // 必须主动重绘才能上屏——否则鼠标处一直是上次渲染的渐缩残影
                current.Redraw();
            }
        }

        /// <summary>
        /// 尾迹：从最后一个真实点延伸到预测末端。各点压力同样按"到合成笔尖的距离"
        /// 套 RampRatio 阶梯（种子点 d=predictionCount，预测点 i 的 d=predictionCount-1-i），
        /// 与真实轨迹的回填在接缝处严格连续——笔锋是一个整体，不区分真实/预测。
        /// 无预测（慢速/停笔）时撤掉尾迹，此时笔锋=基类原始最后 9 点渐缩（原始行为）。
        /// </summary>
        private void RepaintTail(List<Point> predicted)
        {
            if (predicted.Count == 0 || _pointDescription == null)
            {
                // 慢速/停笔：撤掉尾迹（下次加速重新挂载）；笔锋由 ApplyCombinedTaper(0) 呈现
                ClearTail();
                return;
            }

            EnsureTail(base.Points[base.Points.Count - 1]);
            if (_tailVisual == null || _tailStroke == null)
            {
                return;
            }

            int t = predicted.Count;
            var pts = new StylusPointCollection(_pointDescription);

            // 种子点 = 最后一个真实点，d = t（与 ApplyCombinedTaper 对该点的赋值一致）
            StylusPoint seed = base.Points[base.Points.Count - 1];
            seed.PressureFactor = TailPressure(_rawPressures[_rawPressures.Count - 1], t);
            pts.Add(seed);

            for (int i = 0; i < t; i++)
            {
                int d = t - 1 - i;                       // 0 = 预测末端（合成笔尖）
                float p = TailPressure(_lastPressure, d);
                pts.Add(new StylusPoint(predicted[i].X, predicted[i].Y, p));
            }
            _tailStroke.StylusPoints = pts;
            _tailVisual.Redraw();
        }

        private static float TailPressure(float raw, int distanceFromTip)
        {
            float p = distanceFromTip < RampRatio.Length
                ? raw / RampRatio[distanceFromTip]
                : raw;
            return p < MinTailPressure ? MinTailPressure : p;
        }

        private void EnsureTail(StylusPoint seed)
        {
            if (_tailVisual != null)
            {
                return;
            }
            _tailVisual = new StrokeVisual(base.DrawingAttributes);
            // WPF Stroke 不接受空点集，先放种子点，随后 RepaintTail 全量替换。
            var init = new StylusPointCollection(_pointDescription);
            init.Add(seed);
            _tailStroke = new Stroke(init, base.DrawingAttributes);
            _tailVisual.Stroke = _tailStroke;
            base.AddVisual(_tailVisual);    // 追加到 VisualCollection 末尾 → 叠在笔尖上方
            _tailAttached = true;
        }

        private void ClearTail()
        {
            if (_tailAttached && _tailVisual != null)
            {
                base.RemoveVisual(_tailVisual);
            }
            _tailAttached = false;
            _tailVisual = null;
            _tailStroke = null;
        }

        private double NowMs()
        {
            return (double)System.Diagnostics.Stopwatch.GetTimestamp() * 1000.0
                   / System.Diagnostics.Stopwatch.Frequency;
        }
    }
}
