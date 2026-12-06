// PredictorCameraSoftPenMode.cs
// 作为 DefaultPenMode 注入的模式类：唯一职责是把 CreateDynamicInk 换成带预测的版本。
// 其余行为（书写开始/完成事件广播等）完全继承 CameraSoftPenMode。
using System;
using Cvte.Paint.Inks;
using EasiCamera;

namespace EasiCameraPredictor
{
    public sealed class PredictorCameraSoftPenMode : CameraSoftPenMode
    {
        protected override DynamicInk CreateDynamicInk()
        {
            return new PredictorSoftPenDynamicInk(base.CurrentSlide, base.InkBoardSettings)
            {
                InkId = Guid.NewGuid().ToString("N")
            };
        }
    }
}
