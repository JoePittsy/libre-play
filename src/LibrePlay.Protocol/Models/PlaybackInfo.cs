namespace AirPlay.Models
{
    /// <summary>Playback status the app reports back for AirPlay-video GET /playback-info.</summary>
    public struct PlaybackInfo
    {
        public bool ReadyToPlay;
        public double DurationSeconds;
        public double PositionSeconds;
        public double Rate;        // 0 = paused, 1 = playing
        public bool Stalled;
    }
}
