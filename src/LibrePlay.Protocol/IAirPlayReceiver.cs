using System;
using System.Threading;
using System.Threading.Tasks;
using AirPlay.Models;

namespace AirPlay
{
    public interface IAirPlayReceiver
    {
        event EventHandler<decimal> OnSetVolumeReceived;
        event EventHandler<H264Data> OnH264DataReceived;

        Task StartListeners(CancellationToken cancellationToken);

        Task StartMdnsAsync();
    }
}
