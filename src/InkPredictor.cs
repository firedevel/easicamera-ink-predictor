using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Windows.Ink;
using System.Windows.Input;
using System.Windows.Media;
using Cvte.Paint.Inks;
using Prediction;

// EasiCamera 输入预测（Ink Prediction）
//
// 把 EasiNote5C 的笔迹输入预测搬到 EasiCamera，固定 120ms 预测时长，不移植任何 UI / 板级设置。
//
// 实时笔迹只有一条链路（鼠标、触摸、压感笔都走这里）：
//
//   PenMode → DynamicInk.AppendPoints → SoftPenDynamicInk（画 StrokeVisual）
//     入口：DynamicInkPredictor.OnAppendPoints   （dnSpy 补丁 A）
//     定稿：DynamicInkPredictor.ClearPredictVisual（dnSpy 补丁 B，AsStatic 开头）
//
// DynamicRenderer / InkStrokeTipBuilder 那条链（HardPenBoardWritingMode）实测不会被触发，
// 相关实现已删除，不需要改 GetInkStrokeTipBuilder。
//
// 只做渲染增强：预测层是挂上去的独立 Visual，任何异常都被吞掉，绝不打断正常书写。
// 补丁步骤见 docs/patch-guide.md。

namespace Cvte.Paint.Ink.InkPredictors
{
    /// <summary>
    /// 「新墨迹」体系（<see cref="DynamicInk"/>）的预测注入点，覆盖鼠标与触摸。
    /// </summary>
    public static class DynamicInkPredictor
    {
        /// <summary>
        /// 固定的预测时长（毫秒）。不读任何 UI / 板级设置，只在编译期由 csproj 的
        /// <c>PredictDurationMs</c> 决定（30 / 60 / 120 / 160 四个预编译变体）。
        /// </summary>
#if PREDICT_DURATION_30
        internal const double PredictDurationMilliseconds = 30.0;
#elif PREDICT_DURATION_60
        internal const double PredictDurationMilliseconds = 60.0;
#elif PREDICT_DURATION_160
        internal const double PredictDurationMilliseconds = 160.0;
#else
        internal const double PredictDurationMilliseconds = 120.0;
#endif

        /// <summary>一笔一份状态，随墨迹对象一起被回收。</summary>
        private static readonly ConditionalWeakTable<DynamicInk, InkState> States =
            new ConditionalWeakTable<DynamicInk, InkState>();

        /// <summary>
        /// <c>DynamicInk.AddVisual</c> / <c>RemoveVisual</c> 是 protected，外部程序集调不到，
        /// 这里缓存成委托（每包点各一次，开销可忽略）。
        /// </summary>
        private static readonly Action<DynamicInk, Visual> AddVisual = CreateVisualAccessor("AddVisual");

        private static readonly Action<DynamicInk, Visual> RemoveVisual = CreateVisualAccessor("RemoveVisual");

        /// <summary>
        /// <c>SegmentedRenderingDynamicInk.CurrentStrokeVisual</c>（protected）的 getter 缓存。
        /// <para>
        /// 这个属性声明在 <see cref="DynamicInk"/> 的**子类**上，所以必须按运行时类型向上找；
        /// 从 <see cref="DynamicInk"/> 往基类找永远为 null（早期版本踩过，接缝一直用兜底值）。
        /// </para>
        /// </summary>
        private static readonly Dictionary<Type, MethodInfo> GetterCache = new Dictionary<Type, MethodInfo>();

        /// <summary>
        /// 注入到 <c>DynamicInk.AppendPoints(StylusPoint[] points)</c> 的开头（dnSpy 补丁 A）。
        /// <para>
        /// 一个输入包调一次（触摸 2~4 点、鼠标 1 点），取包内最后一个点作为本包的笔尖位置。
        /// </para>
        /// <para>
        /// 参数故意声明成 <see cref="object"/>：IL 里只需写 <c>System.Object</c>，
        /// 不用拼 <c>class Cvte.Paint.Inks.DynamicInk</c> 这类容易被 dnSpy 判错的全限定类型名。
        /// </para>
        /// </summary>
        public static void OnAppendPoints(object inkObject, object pointsObject)
        {
            DynamicInk ink = inkObject as DynamicInk;
            StylusPoint[] points = pointsObject as StylusPoint[];

            if (ink == null || points == null || points.Length == 0
                || AddVisual == null || RemoveVisual == null)
            {
                return;
            }

            try
            {
                States.GetValue(ink, CreateState).Predict(ink, points[points.Length - 1]);
            }
            catch (Exception)
            {
                // 预测只是渲染增强，任何异常都不应打断书写。
            }
        }

        /// <summary>
        /// 注入到 <c>SegmentedRenderingDynamicInk.AsStatic()</c> 的开头（dnSpy 补丁 B）。
        /// <para>
        /// 语义是**定稿**：不移除预测层，让随后的 AsStatic 把它一起并进最终笔迹，松手时不回缩。
        /// 这里只解除引用，避免它再被当成「上一包的临时预测」删掉。
        /// </para>
        /// <para>
        /// 名字沿用最初「摘掉预测视觉」的版本，因为 IL 补丁按名字绑定，不要改。
        /// </para>
        /// </summary>
        public static void ClearPredictVisual(object inkObject)
        {
            DynamicInk ink = inkObject as DynamicInk;
            if (ink == null)
            {
                return;
            }

            InkState state;
            if (States.TryGetValue(ink, out state))
            {
                state.Detach();
            }
        }

        private static InkState CreateState(DynamicInk ink)
        {
            return new InkState();
        }

        private static Action<DynamicInk, Visual> CreateVisualAccessor(string methodName)
        {
            try
            {
                MethodInfo method = typeof(DynamicInk).GetMethod(
                    methodName, BindingFlags.Instance | BindingFlags.NonPublic);
                if (method == null)
                {
                    return null;
                }

                return (Action<DynamicInk, Visual>) Delegate.CreateDelegate(
                    typeof(Action<DynamicInk, Visual>), method);
            }
            catch (Exception)
            {
                return null;
            }
        }

        private static MethodInfo ResolveCurrentStrokeVisualGetter(Type inkType)
        {
            lock (GetterCache)
            {
                MethodInfo getter;
                if (GetterCache.TryGetValue(inkType, out getter))
                {
                    return getter;
                }

                Type current = inkType;
                while (current != null && getter == null)
                {
                    PropertyInfo property = current.GetProperty(
                        "CurrentStrokeVisual",
                        BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public
                        | BindingFlags.DeclaredOnly);
                    if (property != null)
                    {
                        getter = property.GetGetMethod(true);
                    }

                    current = current.BaseType;
                }

                GetterCache[inkType] = getter;
                return getter;
            }
        }

        /// <summary>一笔的预测状态。</summary>
        private sealed class InkState
        {
            private readonly PredictorCore _core = new PredictorCore(PredictDurationMilliseconds);

            /// <summary>当前挂在墨迹上的预测层。每包点重建一次，保证它永远在最上层。</summary>
            private StrokeVisual _visual;

            public void Predict(DynamicInk ink, StylusPoint point)
            {
                // 软笔会把新点压力砍到 1/10（SoftPenStrokeBuilder），屏幕上笔尖永远是细的，
                // 所以这里取「最近几个满宽点」重画一遍盖掉细尖，预测段再从满宽收笔。
                List<StylusPoint> body = ResolveBodyPoints(ink);

                // 预测点的模板必须是「已经画在屏幕上的点」：它的 StylusPointDescription 与 Stroke
                // 里其他点一致才能 Add 进同一个集合。用 AppendPoints 的原始设备点会带上
                // Azimuth/Altitude/Twist 等额外属性，description 不匹配时 Add 抛异常，
                // 表现就是「鼠标有预测、笔和触摸完全没有」。
                StylusPoint template;
                float startPressure;
                if (body != null && body.Count > 0)
                {
                    template = body[body.Count - 1];
                    startPressure = template.PressureFactor;
                }
                else
                {
                    template = new StylusPoint(point.X, point.Y, point.PressureFactor);
                    startPressure = point.PressureFactor;
                }

                _core.Predict(point.X, point.Y, template, startPressure);
                StylusPointCollection predicted = _core.Predicted;

                // 先摘掉上一包的预测段，再按本包结果重新挂，避免累积。
                DetachVisual(ink);

                if (predicted == null || predicted.Count == 0)
                {
                    return;
                }

                StrokeVisual visual = new StrokeVisual(ink.DrawingAttributes);

                try
                {
                    if (body != null)
                    {
                        for (int i = 0; i < body.Count; i++)
                        {
                            visual.Add(body[i]);
                        }
                    }
                    else
                    {
                        // 取不到可视笔迹时只从真实笔尖接上，位置连续但盖不住细尖。
                        visual.Add(template);
                    }

                    for (int i = 0; i < predicted.Count; i++)
                    {
                        visual.Add(predicted[i]);
                    }
                }
                catch (Exception)
                {
                    // description 不匹配时宁可不出预测，也不要抛到上层打断书写。
                    return;
                }

                visual.Redraw();
                AddVisual(ink, visual);
                _visual = visual;
            }

            /// <summary>
            /// 取可视笔迹里「已经到满宽」的那一段（从最后一个满宽点直到末端），压力统一抬成满宽。
            /// 满宽取这段笔迹里出现过的最大压力（≈1.0），不是 AppendPoints 原始点的压力（鼠标通常 0.5）。
            /// </summary>
            private static List<StylusPoint> ResolveBodyPoints(DynamicInk ink)
            {
                MethodInfo getter = ResolveCurrentStrokeVisualGetter(ink.GetType());
                if (getter == null)
                {
                    return null;
                }

                try
                {
                    StrokeVisual current = getter.Invoke(ink, null) as StrokeVisual;
                    Stroke stroke = current == null ? null : current.Stroke;
                    StylusPointCollection points = stroke == null ? null : stroke.StylusPoints;
                    if (points == null || points.Count == 0)
                    {
                        return null;
                    }

                    float fullPressure = 0f;
                    for (int i = 0; i < points.Count; i++)
                    {
                        if (points[i].PressureFactor > fullPressure)
                        {
                            fullPressure = points[i].PressureFactor;
                        }
                    }

                    float threshold = fullPressure * 0.9f;
                    int start = points.Count - 1;
                    while (start > 0 && points[start].PressureFactor < threshold)
                    {
                        start--;
                    }

                    List<StylusPoint> body = new List<StylusPoint>(points.Count - start);
                    for (int i = start; i < points.Count; i++)
                    {
                        StylusPoint item = points[i];
                        item.PressureFactor = fullPressure;
                        body.Add(item);
                    }

                    return body;
                }
                catch (Exception)
                {
                    return null;
                }
            }

            /// <summary>落笔时调用：保留预测层，只放开引用（AsStatic 会把它合并进笔迹）。</summary>
            public void Detach()
            {
                _visual = null;
            }

            private void DetachVisual(DynamicInk ink)
            {
                if (_visual == null)
                {
                    return;
                }

                DynamicInkPredictor.RemoveVisual(ink, _visual);
                _visual = null;
            }
        }
    }

    /// <summary>
    /// 原生预测器（<c>libinkprediction-csharp.dll</c>）的封装：生命周期 + 一次预测调用。
    /// <para>
    /// 尾巴长度**不完全交给原生**：触摸上报的包间隔并不均匀，原生按「相邻两包位移 ÷ 时间差」
    /// 估速度，匀速滑动也会算出忽大忽小的速度，尾巴长度于是跟着一跳一跳。
    /// </para>
    /// <para>
    /// 所以这里改成：长度由我们自己按**时间窗**估速度（窗口平均 + 时间常数平滑 + 单帧伸缩限幅），
    /// 原生的输出只当**形状**（往哪弯、弯多少），按弧长归一化后缩放到目标长度。
    /// </para>
    /// </summary>
    internal sealed class PredictorCore
    {
        // ==== 长度平滑参数：想调手感只改这里 ====

        /// <summary>估速度用的时间窗（毫秒）。调大更稳但更迟钝。</summary>
        private const double SpeedWindowMilliseconds = 90.0;

        /// <summary>速度的时间常数（毫秒）。调大更平滑、跟手变慢。</summary>
        private const double SpeedTimeConstantMilliseconds = 45.0;

        /// <summary>单包允许的最大伸长倍数（急加速时）。</summary>
        private const double MaxGrowthPerFrame = 1.18;

        /// <summary>单包允许的最大收缩倍数（急停时）。</summary>
        private const double MaxShrinkPerFrame = 0.85;

        /// <summary>尾巴长度上限（像素），防止异常速度炸出一根长线。</summary>
        private const double MaxTailPixels = 400.0;

        /// <summary>速度采样队列容量（一个时间窗内的样本数，够用即可）。</summary>
        private const int SampleCapacity = 24;

        private readonly InkPredictor _predictor;
        private readonly Stopwatch _clock;
        private readonly double _durationMilliseconds;

        private readonly double[] _sampleX = new double[SampleCapacity];
        private readonly double[] _sampleY = new double[SampleCapacity];
        private readonly double[] _sampleTime = new double[SampleCapacity];
        private int _sampleStart;
        private int _sampleCount;

        private bool _isStarted;
        private bool _hasSpeed;
        private bool _hasLength;
        private double _smoothedSpeed;
        private double _lastLength;
        private double _lastPredictMilliseconds;

        public PredictorCore(double predictDurationMilliseconds)
        {
            _clock = Stopwatch.StartNew();
            _durationMilliseconds = predictDurationMilliseconds;
            try
            {
                _predictor = new InkPredictor();
                _predictor.setPredictDuration(predictDurationMilliseconds);
            }
            catch (Exception)
            {
                // 原生库缺失或初始化失败时静默退化：Predicted 恒为 null，不影响正常书写。
                _predictor = null;
            }
        }

        /// <summary>本包算出来的预测点；没出点时为 null。</summary>
        public StylusPointCollection Predicted { get; private set; }

        /// <summary>
        /// 用本包最后一个点喂一次预测器：一笔只在第一次调用时做 <c>onPointStart</c>，
        /// 之后都做 <c>onPointMove</c>。
        /// </summary>
        /// <param name="x">本包最后一点的 X（预测出发点）。</param>
        /// <param name="y">本包最后一点的 Y。</param>
        /// <param name="template">
        /// 复制属性用的点，必须是**已经画在屏幕上的点**：预测点的 StylusPointDescription
        /// 要和所在 Stroke 一致，否则 Add 会抛异常（笔/触摸设备最容易踩）。
        /// </param>
        /// <param name="startPressure">起始笔压（当前满宽压力）。预测点从这里起步并收笔。</param>
        public void Predict(double x, double y, StylusPoint template, float startPressure)
        {
            if (_predictor == null)
            {
                return;
            }

            try
            {
                // 时间戳必须真实递增：传常量时原生算出的速度恒为 0，预测点与笔尖重合。
                double now = _clock.Elapsed.TotalMilliseconds;
                long timestamp = (long) Math.Round(now);

                if (!_isStarted)
                {
                    _predictor.onPointStart((float) x, (float) y, timestamp, 1f, 0f, 0f);
                    _isStarted = true;
                    PushSample(x, y, now);
                    _lastPredictMilliseconds = now;
                    return;
                }

                PushSample(x, y, now);

                double speed;
                double directionX;
                double directionY;
                ResolveWindowMotion(now, out speed, out directionX, out directionY);

                double length = ResolveTailLength(speed, now);

                PointF[] native = _predictor.onPointMove((float) x, (float) y, timestamp, 1f, 0f, 0f);
                PointF[] tail = NormalizeTail(native, x, y, length, directionX, directionY);

                if (tail == null || tail.Length == 0)
                {
                    Predicted = null;
                    return;
                }

                StylusPointCollection collection =
                    new StylusPointCollection(template.Description, tail.Length);
                for (int i = 0; i < tail.Length; i++)
                {
                    StylusPoint predictedPoint = template;
                    predictedPoint.X = tail[i].x;
                    predictedPoint.Y = tail[i].y;

                    // 越靠尾巴越细，形成自然收笔。
                    float progress = (i + 1f) / tail.Length;
                    SetPressure(ref predictedPoint, ClampPressure(startPressure * (1f - 0.35f * progress)));
                    collection.Add(predictedPoint);
                }

                Predicted = collection;
            }
            catch (Exception)
            {
                // 预测只是渲染增强，任何异常都不应打断书写。
                Predicted = null;
            }
        }

        /// <summary>
        /// 记录一次笔尖位置。同一毫秒内的多点（触摸包常见）只更新位置，不新增样本，
        /// 否则时间窗里全是 dt≈0 的样本，速度会被抬到无穷大。
        /// </summary>
        private void PushSample(double x, double y, double now)
        {
            if (_sampleCount > 0)
            {
                int last = (_sampleStart + _sampleCount - 1) % SampleCapacity;
                if (now - _sampleTime[last] < 1.0)
                {
                    _sampleX[last] = x;
                    _sampleY[last] = y;
                    return;
                }
            }

            if (_sampleCount == SampleCapacity)
            {
                _sampleStart = (_sampleStart + 1) % SampleCapacity;
                _sampleCount--;
            }

            int index = (_sampleStart + _sampleCount) % SampleCapacity;
            _sampleX[index] = x;
            _sampleY[index] = y;
            _sampleTime[index] = now;
            _sampleCount++;

            // 丢掉时间窗外的旧样本，至少保留两个（否则算不出速度）。
            while (_sampleCount > 2 && now - _sampleTime[_sampleStart] > SpeedWindowMilliseconds)
            {
                _sampleStart = (_sampleStart + 1) % SampleCapacity;
                _sampleCount--;
            }
        }

        /// <summary>
        /// 用整个时间窗估速度：走的是**路径长度**（不是首尾直线），转弯时不会低估；
        /// 方向取首尾位移，作为原生没出点时的兜底方向。
        /// </summary>
        private void ResolveWindowMotion(
            double now, out double speed, out double directionX, out double directionY)
        {
            speed = 0;
            directionX = 0;
            directionY = 0;

            if (_sampleCount < 2)
            {
                return;
            }

            int first = _sampleStart;
            int last = (_sampleStart + _sampleCount - 1) % SampleCapacity;

            double path = 0;
            for (int i = 1; i < _sampleCount; i++)
            {
                int previous = (_sampleStart + i - 1) % SampleCapacity;
                int current = (_sampleStart + i) % SampleCapacity;
                path += Distance(
                    _sampleX[previous], _sampleY[previous], _sampleX[current], _sampleY[current]);
            }

            double span = _sampleTime[last] - _sampleTime[first];
            if (span >= 1.0)
            {
                speed = path / span * 1000.0;
            }

            directionX = _sampleX[last] - _sampleX[first];
            directionY = _sampleY[last] - _sampleY[first];
        }

        /// <summary>
        /// 目标尾巴长度（像素）= 平滑后的速度 × 预测时长，再按时间常数平滑一次并限幅。
        /// </summary>
        private double ResolveTailLength(double speed, double now)
        {
            double dt = now - _lastPredictMilliseconds;
            _lastPredictMilliseconds = now;
            if (dt < 0)
            {
                dt = 0;
            }
            else if (dt > 120)
            {
                dt = 120;
            }

            if (!_hasSpeed)
            {
                // 一笔的第一次预测直接用当前值，避免从 0 爬升时尾巴先"长出来"。
                _smoothedSpeed = speed;
                _hasSpeed = true;
            }
            else
            {
                double alpha = 1 - Math.Exp(-dt / SpeedTimeConstantMilliseconds);
                _smoothedSpeed += (speed - _smoothedSpeed) * alpha;
            }

            double length = _smoothedSpeed * _durationMilliseconds / 1000.0;
            if (length > MaxTailPixels)
            {
                length = MaxTailPixels;
            }
            else if (length < 0)
            {
                length = 0;
            }

            if (!_hasLength || _lastLength <= 0.5)
            {
                _lastLength = length;
                _hasLength = true;
                return length;
            }

            double ratio = length / _lastLength;
            if (ratio > MaxGrowthPerFrame)
            {
                ratio = MaxGrowthPerFrame;
            }
            else if (ratio < MaxShrinkPerFrame)
            {
                ratio = MaxShrinkPerFrame;
            }

            _lastLength = _lastLength * ratio;
            return _lastLength;
        }

        /// <summary>
        /// 把原生的点当作**形状**，缩放到目标长度：按自身弧长算比例，逐点相对笔尖缩放。
        /// 原生没出点时用时间窗方向画一条直尾巴，避免尾巴一帧有一帧无地闪。
        /// </summary>
        private static PointF[] NormalizeTail(
            PointF[] native, double x, double y, double length,
            double directionX, double directionY)
        {
            if (length < 1.0)
            {
                return null;
            }

            if (native != null && native.Length > 0)
            {
                double arc = Distance(x, y, native[0].x, native[0].y);
                for (int i = 1; i < native.Length; i++)
                {
                    arc += Distance(
                        native[i - 1].x, native[i - 1].y, native[i].x, native[i].y);
                }

                if (arc > 1.0)
                {
                    double scale = length / arc;
                    if (scale < 0.2)
                    {
                        scale = 0.2;
                    }
                    else if (scale > 6.0)
                    {
                        scale = 6.0;
                    }

                    PointF[] scaled = new PointF[native.Length];
                    for (int i = 0; i < native.Length; i++)
                    {
                        scaled[i] = new PointF(
                            (float) (x + (native[i].x - x) * scale),
                            (float) (y + (native[i].y - y) * scale));
                    }

                    return scaled;
                }
            }

            return BuildStraightTail(x, y, length, directionX, directionY);
        }

        private static PointF[] BuildStraightTail(
            double x, double y, double length, double directionX, double directionY)
        {
            double magnitude = Math.Sqrt(directionX * directionX + directionY * directionY);
            if (magnitude < 0.001)
            {
                return null;
            }

            directionX /= magnitude;
            directionY /= magnitude;

            const int steps = 4;
            PointF[] tail = new PointF[steps];
            for (int i = 0; i < steps; i++)
            {
                double distance = length * (i + 1) / steps;
                tail[i] = new PointF(
                    (float) (x + directionX * distance),
                    (float) (y + directionY * distance));
            }

            return tail;
        }

        private static double Distance(double x1, double y1, double x2, double y2)
        {
            double dx = x2 - x1;
            double dy = y2 - y1;
            return Math.Sqrt(dx * dx + dy * dy);
        }

        private static float ClampPressure(float pressure)
        {
            if (pressure < 0.05f)
            {
                return 0.05f;
            }

            return pressure > 1f ? 1f : pressure;
        }

        /// <summary>
        /// 设置笔压。设备描述里没有 NormalPressure 时直接忽略，
        /// 不能让它把整段预测带崩。
        /// </summary>
        private static void SetPressure(ref StylusPoint point, float pressure)
        {
            try
            {
                point.PressureFactor = pressure;
            }
            catch (Exception)
            {
            }
        }
    }
}
