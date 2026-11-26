using System;

namespace ThreeAxisControl
{
    internal interface IMotionController : IDisposable
    {
        void Connect();
        AxisState ReadAxis(int axis);
        void MoveRelative(int axis, int pulses, int? speed);
        void StopAll();
    }

    internal sealed class AxisState
    {
        public AxisState(int? position, bool? moving, bool? positiveLimit = null,
            bool? negativeLimit = null, bool? alarm = null)
        {
            Position = position;
            Moving = moving;
            PositiveLimit = positiveLimit;
            NegativeLimit = negativeLimit;
            Alarm = alarm;
        }

        public int? Position { get; }
        public bool? Moving { get; }
        public bool? PositiveLimit { get; }
        public bool? NegativeLimit { get; }
        public bool? Alarm { get; }
    }
}
