///////////////////////////////////////////////////////////////////
// This file contains modified code from 'Ryzom - MMORPG Framework'
// http://dev.ryzom.com/projects/ryzom/
// which is released under GNU Affero General Public License.
// http://www.gnu.org/licenses/
// Copyright 2010 Winch Gate Property Limited
///////////////////////////////////////////////////////////////////

using API.Logger;
using API.Network.Web;
using Client.Config;
using System;
using System.Diagnostics;
using System.Threading;

namespace Client.Network.Web
{
    public class WebigThread
    {
        private bool _running;

        private Thread _thread;

        private readonly ILogger _logger;
        private readonly RyzomClient _client;
        private readonly IWebTransfer _transfer;
        private readonly Random _random;

        private static readonly Random Random = new Random();

        public WebigThread(RyzomClient client, IWebTransfer transfer)
        {
            _client = client;
            _transfer = transfer;
            _logger = _client.GetLogger();
            _running = false;
            _thread = null;
            // instance-local seed so concurrent clients pick different notification URLs
            _random = new Random(unchecked(Environment.TickCount * 31 + transfer.GetHashCode()));
        }

        /// <summary>
        /// Starts the notification loop once; a running thread is left alone.
        /// </summary>
        public void Start()
        {
            if (_running)
                return;

            // initialize curl outside thread
            _thread = new Thread(Run);
            Debug.Assert(_thread != null);
            _thread.Start();
            _logger.Debug("WebIgNotification thread started");
        }

        /// <summary>
        /// Stops the notification loop and waits for the worker to leave.
        /// </summary>
        public void Stop()
        {
            _running = false;
            _thread?.Join(2000);
            _thread = null;
        }

        /// <summary>
        /// Called when a thread is run.
        /// </summary>
        private void Run()
        {
            var config = _client.Config;
            if (config.WebIgNotifInterval == 0)
            {
                _running = false;
                _logger.Warn("ClientCfg.WebIgNotifInterval == 0, notification thread not running");
                return;
            }

            var domain = config.WebIgMainDomain;
            var ms = (uint)(config.WebIgNotifInterval * 60 * 1000);

            _running = true;

            // first time, we wait a small amount of time to be sure everything is initialized
            Thread.Sleep(30 * 1000);

            while (_running)
            {
                var url = $"{domain}/index.php?app=notif&format=lua&rnd={RandomString()}";
                var result = _transfer.Get(url);

                if (!result.IsSuccessStatusCode)
                {
                    _client.Log.Warn($"Webig update returned '{result.ReasonPhrase}'");
                }
                else
                {
                    _client.Log.Info("Webig update successful.");
                }

                SleepLoop(ms);
            }
        }

        private void SleepLoop(uint ms)
        {
            // use smaller sleep time so stopThread() will not block too long - tick is 100ms
            var ticks = ms / 100;

            while (_running && ticks > 0)
            {
                Thread.Sleep(100);
                ticks--;
            }
        }

        private string RandomString()
        {
            const string chars = "0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZ";
            var s = new char[32];

            for (var i = 0; i < s.Length; i++)
            {
                s[i] = chars[_random.Next(chars.Length)];
            }

            return new string(s);
        }
    }
}
