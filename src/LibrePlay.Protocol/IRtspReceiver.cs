using AirPlay.Models;

namespace AirPlay
{
    public interface IRtspReceiver
    {
        void OnSetVolume(decimal volume);
        void OnData(H264Data data);
        void OnPCMData(PcmData data);

        // AirPlay-video ("AirPlay just this video") control. The receiver only relays these;
        // the host app performs the actual URL playback and reports status back.
        void OnStartVideo(string contentLocation, double startPosition);
        void OnStopVideo();
        void OnSetPlaybackRate(double rate);
        void OnScrub(double positionSeconds);
        PlaybackInfo GetPlaybackInfo();
    }
}
