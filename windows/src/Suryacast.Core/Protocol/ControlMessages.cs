namespace Suryacast.Core.Protocol
{
    public struct TouchEvent
    {
        public const byte ACTION_DOWN = 0;
        public const byte ACTION_UP = 1;
        public const byte ACTION_MOVE = 2;

        public byte Action;
        public int PointerId;
        public float X; // Normalized 0.0 to 1.0
        public float Y; // Normalized 0.0 to 1.0
        public float Pressure;

        public TouchEvent(byte action, int pointerId, float x, float y, float pressure = 1.0f)
        {
            Action = action;
            PointerId = pointerId;
            X = x;
            Y = y;
            Pressure = pressure;
        }
    }

    public struct KeyEvent
    {
        public const byte ACTION_DOWN = 0;
        public const byte ACTION_UP = 1;

        public const int KEYCODE_HOME = 3;
        public const int KEYCODE_BACK = 4;
        public const int KEYCODE_APP_SWITCH = 187;

        public byte Action;
        public int KeyCode;

        public KeyEvent(byte action, int keyCode)
        {
            Action = action;
            KeyCode = keyCode;
        }
    }
}
