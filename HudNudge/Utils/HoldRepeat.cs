namespace HudNudge
{
    /// <summary>
    /// Repeat timing for a held key or button: fires when it's pressed, then again after a delay and
    /// steadily from there while it's held.
    /// </summary>
    public sealed class HoldRepeat
    {
        private const double FirstRepeatDelay = 0.50;
        private const double RepeatDelay = 0.10;

        private bool held;
        private double nextTime;

        /// <summary>Call every frame. Returns true when the action should happen this frame.</summary>
        public bool Update(bool isHeld, double now)
        {
            if (!isHeld)
            {
                held = false;
                return false;
            }

            if (!held)
            {
                held = true;
                nextTime = now + FirstRepeatDelay;
                return true;
            }

            if (now < nextTime)
                return false;

            nextTime = now + RepeatDelay;
            return true;
        }
    }
}
