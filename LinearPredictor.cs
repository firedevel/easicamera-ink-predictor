// LinearPredictor.cs
// 纯 C# 多点窗口速度外推，替代 5C 的 Prediction.InkPredictor（原生库）。
// 移植自 EasiNote5C 输入预测行为：预测时长由编译参数决定（/p:PredictDurationMs=NN，默认 120）。
// 转弯锐减（用户指定）：相邻两段方向窗的转向角（曲率）平滑后折算到预测视界——
// 视界内预计转向越大视界越短，画圆/急弯时预测几乎消失，避免尾迹甩出真实轨迹。
using System;
using System.Collections.Generic;
using System.Windows;

namespace EasiCameraPredictor
{
    /// <summary>
    /// 线性外推预测器：维护最近输入点窗口，按窗口速度向未来外推 PredictDurationMs。
    /// 外推速度随时间指数衰减，避免笔停/笔起时尾迹过冲。
    /// </summary>
    internal sealed partial class LinearPredictor
    {
        // PredictDurationMs 常量由 csproj 的 GenPredictDuration 目标生成
        // （obj\...\PredictDuration.g.cs），取编译参数 /p:PredictDurationMs=NN，默认 120。

        private const double VelocityWindowMs = 60.0;   // 速度估计窗口
        private const double StepMs = 8.0;              // 预测点步长（≈125Hz 刷新）
        private const double DecayPerStep = 0.985;      // 每步速度衰减（120ms 内约衰减到 80%）
        private const double MaxSpeed = 8000.0;         // 速度上限（px/s），防输入毛刺
        private const double MinSpeed = 10.0;           // 低于该速度不预测（慢速书写无意义）
        private const double MaxHorizonScale = 0.6;     // 视界上限比例（按预测时长计算，用户要求稍小：视界最长 = PredictDurationMs × 0.6）

        // ---- 转弯锐减参数（用户指定：长度随转弯角度锐减）----
        // 相邻两段等长方向窗的弦方向夹角 = 该时段的实际转向角（曲率），
        // 平滑后折算到整个预测视界：预计转向 ≤ TurnFullDeg 全长，≥ TurnZeroDeg 归零。
        private const double TurnSegMs = 24.0;          // 每段方向窗覆盖时长
        private const double TurnMinChordPx = 3.0;      // 段内位移低于此值视为停顿，不更新转向
        private const double TurnJitterPx = 0.8;        // 输入抖动幅度估计（px），自适应噪声死区用
        private const double TurnFullDeg = 12.0;        // 视界内预计转向 ≤ 此值 → 全长（抖动不误伤）
        private const double TurnShortDeg = 22.0;       // ≥ 此值 → 视界压到最短（中等弯=很短）
        private const double TurnZeroDeg = 35.0;        // ≥ 此值 → 预测消失（急弯）
        private const double TurnSharpness = 2.0;       // 锐减指数
        private const double TurnEmaAlpha = 0.5;        // 转向速率平滑系数（每输入点）
        private const double TurnMinScale = 0.1;        // 转弯时视界下限比例（很短，急弯才归零）
        private const double ScaleEmaAlpha = 0.3;       // 视界缩放平滑系数（每帧）：消除长度跳变

        private double _turnRateEma;                    // 平滑转向速率 deg/ms
        private bool _turnRateInit;
        private double _scaleSmooth = 1.0;              // 平滑后的视界缩放
        private bool _scaleInit;
        private double _lastTurnT = -1.0;               // 上次更新 EMA 的输入点时间
        private double _lastAddT = -1.0;

        private struct Sample
        {
            public double T;    // 毫秒（Stopwatch 基准）
            public double X;
            public double Y;
        }

        private readonly List<Sample> _samples = new List<Sample>(32);

        public int SampleCount
        {
            get { return _samples.Count; }
        }

        /// <summary>最后真实点的时间戳（毫秒）。预测从该时刻起外推。</summary>
        public double LastTimeMs
        {
            get { return _samples.Count > 0 ? _samples[_samples.Count - 1].T : 0.0; }
        }

        /// <summary>喂入一个真实输入点。t 为自 Stopwatch 基准以来的毫秒数。</summary>
        public void Add(double tMs, double x, double y)
        {
            if (_lastAddT > 0 && tMs - _lastAddT > 120.0)
            {
                _turnRateInit = false;      // 输入中断（新笔画/长停顿）：转向历史作废
                _scaleInit = false;
            }
            _lastAddT = tMs;
            _samples.Add(new Sample { T = tMs, X = x, Y = y });

            // 只保留速度窗口 + 预测视界所需的历史
            double cutoff = tMs - VelocityWindowMs - PredictDurationMs - 50.0;
            int drop = 0;
            while (drop < _samples.Count - 1 && _samples[drop].T < cutoff)
            {
                drop++;
            }
            if (drop > 0)
            {
                _samples.RemoveRange(0, drop);
            }
        }

        /// <summary>
        /// 计算预测尾迹点。只返回时间在 [fromMs, lastT + PredictDurationMs] 区间的点
        /// （fromMs 之前的时间段认为已被真实笔迹覆盖）。
        /// 慢速书写或样本不足时返回空列表。
        /// </summary>
        public List<Point> Predict(double fromMs)
        {
            var result = new List<Point>(16);
            int n = _samples.Count;
            if (n < 2)
            {
                return result;
            }

            Sample last = _samples[n - 1];

            // ---- 速度估计：窗口内 chord 斜率（比逐点差分抗噪）----
            double tEnd = last.T;
            double tStart = tEnd - VelocityWindowMs;
            int i0 = n - 1;
            while (i0 > 0 && _samples[i0 - 1].T >= tStart)
            {
                i0--;
            }
            Sample first = _samples[i0];
            double dt = tEnd - first.T;
            if (dt < 1.0)
            {
                return result;
            }

            double vx = (last.X - first.X) / dt;    // px/ms
            double vy = (last.Y - first.Y) / dt;
            double speed = Math.Sqrt(vx * vx + vy * vy) * 1000.0;   // px/s

            // ---- 转弯锐减：视界缩放 + EMA 平滑（触控点上报节奏不匀会使原始缩放
            //      小幅跳变，平滑后尾迹长度连续变化，急弯淡出而非瞬间消失）----
            double horizonScale = TurnScale(tEnd, n);
            if (!_scaleInit)
            {
                _scaleSmooth = horizonScale;
                _scaleInit = true;
            }
            else
            {
                _scaleSmooth = ScaleEmaAlpha * horizonScale + (1.0 - ScaleEmaAlpha) * _scaleSmooth;
            }
            horizonScale = _scaleSmooth;
            if (horizonScale <= 0.015)
            {
                return result;      // 急弯：不预测，笔锋由合成笔尖模型退回真实轨迹
            }

            if (speed > MaxSpeed)
            {
                double k = MaxSpeed / speed;
                vx *= k;
                vy *= k;
            }
            if (speed < MinSpeed)
            {
                return result;
            }

            // ---- 视界上限：按预测时长计算（120ms × MaxHorizonScale），快写不再过长 ----
            double horizon = last.T + PredictDurationMs * Math.Min(horizonScale, MaxHorizonScale);
            double px = last.X;
            double py = last.Y;
            double vxStep = vx * StepMs;
            double vyStep = vy * StepMs;

            for (double t = last.T + StepMs; t <= horizon + 1e-6; t += StepMs)
            {
                px += vxStep;
                py += vyStep;
                vxStep *= DecayPerStep;
                vyStep *= DecayPerStep;

                if (t >= fromMs - 1e-6)
                {
                    result.Add(new Point(px, py));
                }
            }
            return result;
        }

        /// <summary>
        /// 转弯锐减缩放：取相邻两段不重叠的方向窗（[t−2·SegMs, t−SegMs] 与 [t−SegMs, t]），
        /// 两段弦方向的夹角 = 该 SegMs 时段内的实际转向角（曲率）。
        /// 按输入点做 EMA 平滑后折算到整个预测视界（rate × PredictDurationMs），
        /// 映射为 [0,1] 视界缩放：预计转向 ≤ TurnFullDeg → 1（全长）；
        /// ≥ TurnZeroDeg → 0（不预测）；中间按锐减指数加速衰减。
        /// 停顿（段内位移过小）或样本不足时沿用当前值，不误伤正常预测。
        /// </summary>
        private double TurnScale(double tEnd, int sampleCount)
        {
            int nLast = sampleCount - 1;

            // 新段：[tEnd - TurnSegMs, tEnd]
            double tN = tEnd - TurnSegMs;
            int iN = nLast;
            while (iN > 0 && _samples[iN - 1].T >= tN)
            {
                iN--;
            }
            if (iN >= nLast)
            {
                return _turnRateInit ? ScaleFromTurn() : 1.0;   // 新段不足 2 点（刚起步）
            }

            Sample nF = _samples[iN];
            Sample nL = _samples[nLast];
            double ndx = nL.X - nF.X;
            double ndy = nL.Y - nF.Y;
            double nd = Math.Sqrt(ndx * ndx + ndy * ndy);
            if (nd < TurnMinChordPx)
            {
                return _turnRateInit ? ScaleFromTurn() : 1.0;   // 停顿/顿笔
            }

            // 旧段：[tEnd - 2*TurnSegMs, tEnd - TurnSegMs]，右端与新段左端对齐（不重叠）
            double tO = tEnd - 2.0 * TurnSegMs;
            int iO = iN;
            while (iO > 0 && _samples[iO - 1].T >= tO)
            {
                iO--;
            }
            if (iO >= iN)
            {
                return _turnRateInit ? ScaleFromTurn() : 1.0;   // 旧段不足
            }

            Sample oF = _samples[iO];
            Sample oL = _samples[iN];
            double odx = oL.X - oF.X;
            double ody = oL.Y - oF.Y;
            double od = Math.Sqrt(odx * odx + ody * ody);
            if (od < TurnMinChordPx)
            {
                return _turnRateInit ? ScaleFromTurn() : 1.0;
            }

            // 两段弦方向夹角 = 该时段实际转向角。先扣除自适应噪声死区：
            // 弦越短方向噪声越大（≈atan(抖动幅度/弦长)），直线慢写的小弦长抖动
            // 若不扣除会被误判成转弯而缩短轨迹。
            double cosA = (ndx * odx + ndy * ody) / (nd * od);
            if (cosA > 1.0)
            {
                cosA = 1.0;
            }
            else if (cosA < -1.0)
            {
                cosA = -1.0;
            }
            double noiseDeg = Math.Atan2(TurnJitterPx, Math.Min(nd, od)) * 180.0 / Math.PI;
            double turnDeg = Math.Acos(cosA) * 180.0 / Math.PI - noiseDeg;
            if (turnDeg < 0.0)
            {
                turnDeg = 0.0;
            }

            // 折算成转向速率（deg/ms），每输入点更新一次 EMA（Predict 每帧都调，需去重）。
            // 两段弦方向各代表各自中点处的切向，两中点相隔约 TurnSegMs，
            // 故 rate = turnDeg / TurnSegMs——用 spanDt（两段合并窗）会低估一半。
            double spanDt = nL.T - oF.T;
            if (spanDt >= 1.0 && _lastTurnT != tEnd)
            {
                _lastTurnT = tEnd;
                double rate = turnDeg / TurnSegMs;
                if (!_turnRateInit)
                {
                    _turnRateEma = rate;
                    _turnRateInit = true;
                }
                else
                {
                    _turnRateEma = TurnEmaAlpha * rate + (1.0 - TurnEmaAlpha) * _turnRateEma;
                }
            }
            return ScaleFromTurn();
        }

        /// <summary>
        /// 平滑转向速率 × 预测视界 = 视界内预计转向角 → 映射为视界缩放（三段）：
        /// ≤ TurnFullDeg → 全长；[Full, Short] → 1.0 锐减到 TurnMinScale（中等弯=很短）；
        /// [Short, Zero) → 保持 TurnMinScale；≥ TurnZeroDeg → 0（急弯直接消失）。
        /// </summary>
        private double ScaleFromTurn()
        {
            if (!_turnRateInit)
            {
                return 1.0;
            }
            double totalDeg = _turnRateEma * PredictDurationMs;
            if (totalDeg <= TurnFullDeg)
            {
                return 1.0;
            }
            if (totalDeg >= TurnZeroDeg)
            {
                return 0.0;
            }
            if (totalDeg >= TurnShortDeg)
            {
                return TurnMinScale;
            }
            double cosFull = Math.Cos(TurnFullDeg * Math.PI / 180.0);
            double cosShort = Math.Cos(TurnShortDeg * Math.PI / 180.0);
            double c = Math.Cos(totalDeg * Math.PI / 180.0);
            double scale = (c - cosShort) / (cosFull - cosShort);
            if (scale > 1.0)
            {
                scale = 1.0;
            }
            else if (scale < 0.0)
            {
                scale = 0.0;
            }
            double s = Math.Pow(scale, TurnSharpness);
            return TurnMinScale + (1.0 - TurnMinScale) * s;
        }
    }
}
