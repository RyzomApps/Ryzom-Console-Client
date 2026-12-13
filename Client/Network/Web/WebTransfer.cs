///////////////////////////////////////////////////////////////////
// This file contains modified code from 'Ryzom - MMORPG Framework'
// http://dev.ryzom.com/projects/ryzom/
// which is released under GNU Affero General Public License.
// http://www.gnu.org/licenses/
// Copyright 2010 Winch Gate Property Limited
///////////////////////////////////////////////////////////////////

using API.Entity;
using API.Helper;
using API.Network.Web;
using Client.Config;
using System;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading.Tasks;

namespace Client.Network.Web
{
    /// <summary>
    /// Requesting websites and images from the web.
    /// </summary>
    public class WebTransfer : IWebTransfer
    {
        private readonly RyzomClient _ryzomClient;
        private readonly HttpClient _httpClient;

        /// <summary>
        /// Contructor for the Transfer class.
        /// </summary>
        /// <param name="ryzomClient">RyzomClient used for session data.</param>
        public WebTransfer(RyzomClient ryzomClient)
        {
            _ryzomClient = ryzomClient;

            // Cookies
            var cookies = new CookieContainer();
            cookies.Add(new Uri(ClientConfig.WebIgMainDomain), new Cookie("ryzomId", _ryzomClient?.SessionData?.Cookie ?? ""));

            // Handler
            var handler = new HttpClientHandler()
            {
                AllowAutoRedirect = true,
                UseCookies = true,
                CookieContainer = cookies,
            };

            // TODO: Add Proxy here

            _httpClient = new HttpClient(handler);
            _httpClient.DefaultRequestHeaders.Clear();
            _httpClient.DefaultRequestHeaders.TryAddWithoutValidation("user-agent", Constants.UserAgent);
            _httpClient.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("*/*"));
            _httpClient.DefaultRequestHeaders.AcceptLanguage.Add(new StringWithQualityHeaderValue(CultureInfo.GetCultureInfo(ClientConfig.LanguageCode).ToString()));
            _httpClient.DefaultRequestHeaders.AcceptCharset.Add(new StringWithQualityHeaderValue("utf-8"));
        }

        /// <summary>
        ///  Send a GET request to the specified Uri including the WebIg parameters.
        /// </summary>
        /// <param name="url">Url the request is sent to.</param>
        /// <returns>Response to the get request.</returns>
        public HttpResponseMessage Get(string url)
        {
            try
            {
                url = AddWebIgParams(url, true);

                var task = Task.Run(() => _httpClient.GetAsync(new Uri(url)));
                task.Wait();

                _ryzomClient.Plugins.OnWebTransfer(url, task.Result);

                return task.Result;
            }
            catch
            {
                return new HttpResponseMessage();
            }
        }

        /// <summary>
        /// Appends special authentication parameters for web integration.
        /// This method enhances the provided URL with necessary authentication details.
        /// </summary>
        /// <param name="url">The original URL to which the authentication parameters will be added.</param>
        /// <param name="trustedDomain">Indicates whether the domain is trusted (e.g. Ryzom App domain).</param>
        /// <returns>A modified URL containing the appended authentication parameters.</returns>
        internal string AddWebIgParams(string url, bool trustedDomain)
        {
            if (!trustedDomain)
                return url;

            if (_ryzomClient.GetApiNetworkManager().GetApiEntityManager().GetApiUserEntity() == null || !_ryzomClient.SessionData.CookieValid)
                return url;

            var userEntity = _ryzomClient.GetApiNetworkManager().GetApiEntityManager().GetApiUserEntity();

            var name = _ryzomClient.GetNetworkManager()?.PlayerSelectedHomeShardName;
            name = EntityHelper.RemoveTitleAndShardFromName(name);

            url += $"{(url.IndexOf('?') != -1 ? "&" : "?")}shardid={_ryzomClient.CharacterHomeSessionId}&name={name}&lang={ClientConfig.LanguageCode}&datasetid={userEntity.DataSetId()}&ig=1";

            var cid = _ryzomClient.SessionData.CookieUserId * 16 + _ryzomClient.GetNetworkManager().PlayerSelectedSlot;
            url += $"&cid={cid}&authkey={GetWebAuthKey()}";

            if (url.IndexOf('$') == -1)
                return url;

            url = url.Replace("$displayName$", userEntity.GetDisplayName()); // FIXME: UrlEncode...
            url = url.Replace("$posx$", userEntity.Pos.X.ToString(CultureInfo.InvariantCulture));
            url = url.Replace("$posy$", userEntity.Pos.Y.ToString(CultureInfo.InvariantCulture));
            url = url.Replace("$posz$", userEntity.Pos.Z.ToString(CultureInfo.InvariantCulture));
            url = url.Replace("$post$", Math.Atan2(userEntity.Front.Y, userEntity.Front.X).ToString(CultureInfo.InvariantCulture));

            return url;
        }

        /// <summary>
        /// Generates a web authentication key
        /// </summary>
        private string GetWebAuthKey()
        {
            if (_ryzomClient.GetApiNetworkManager().GetApiEntityManager().GetApiUserEntity() == null || !_ryzomClient.SessionData.CookieValid)
                return "";

            var cid = _ryzomClient.SessionData.CookieUserId * 16 + _ryzomClient.GetNetworkManager().PlayerSelectedSlot;

            var userEntity = _ryzomClient.GetApiNetworkManager().GetApiEntityManager().GetApiUserEntity();

            var rawKey = $"{_ryzomClient.CharacterHomeSessionId}{userEntity.GetDisplayName()}{cid}'{_ryzomClient.SessionData.Cookie}'";

            return Misc.GetMD5(rawKey).ToLower();
        }
    }
}