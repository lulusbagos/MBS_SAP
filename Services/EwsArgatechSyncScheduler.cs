using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace MBS_SAP.Services
{
    /// <summary>
    /// Background scheduler yang menyinkronkan data live dari ews.argatech.com
    /// ke tabel DB_Xtens (tbl_m_device, tbl_m_sensor, tbl_r_device_sensor, tbl_t_sensor_reading)
    /// setiap 1 jam secara otomatis (termasuk sync awal saat aplikasi startup).
    /// </summary>
    public class EwsArgatechSyncScheduler : BackgroundService
    {
        private readonly EwsArgatechService _ewsService;
        private readonly IConfiguration _configuration;
        private readonly ILogger<EwsArgatechSyncScheduler> _logger;
        private static readonly TimeSpan SyncInterval = TimeSpan.FromHours(1);

        public EwsArgatechSyncScheduler(
            EwsArgatechService ewsService,
            IConfiguration configuration,
            ILogger<EwsArgatechSyncScheduler> logger)
        {
            _ewsService = ewsService;
            _configuration = configuration;
            _logger = logger;
        }

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(15), stoppingToken);
            }
            catch (TaskCanceledException)
            {
                return;
            }

            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    if (_ewsService.IsConfigured)
                    {
                        var xtensConn = _configuration.GetConnectionString("XtensConnection");
                        if (!string.IsNullOrWhiteSpace(xtensConn))
                        {
                            var res = await _ewsService.SyncToDbXtensAsync(xtensConn, 200.0);
                            if (res.Success)
                            {
                                _logger.LogInformation("EwsArgatechSyncScheduler: {Message}", res.Message);
                            }
                            else
                            {
                                _logger.LogWarning("EwsArgatechSyncScheduler: {Message}", res.Message);
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "EwsArgatechSyncScheduler: Error during scheduled sync to DB_Xtens.");
                }

                try
                {
                    await Task.Delay(SyncInterval, stoppingToken);
                }
                catch (TaskCanceledException)
                {
                    break;
                }
            }
        }
    }
}
