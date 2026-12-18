using Newtonsoft.Json;
using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading.Tasks;
using Unosoft.EFactoringManager.BillyServices.DTO;

namespace Unosoft.EFactoringManager.BillyServices.Helper.Rest
{
    class RestClientHelper
    {
        #region Atributos
        /// <summary>
        /// Máximo de conexiones simultáneas hacia Billy. En .NET Framework el límite por defecto
        /// es 2 por host, lo que impediría consultar en paralelo.
        /// </summary>
        private const int MaxConexionesPorServidor = 20;

        /// <summary>
        /// HttpClient compartido: crear uno por petición agota los sockets (TIME_WAIT)
        /// cuando se consultan miles de facturas.
        /// </summary>
        private static readonly HttpClient httpClient = CrearHttpClient();
        #endregion

        private static HttpClient CrearHttpClient()
        {
            var handler = new HttpClientHandler
            {
                MaxConnectionsPerServer = MaxConexionesPorServidor
            };

            var client = new HttpClient(handler)
            {
                Timeout = TimeSpan.FromSeconds(60)
            };
            client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            return client;
        }

        public async Task<BillyResponse<T>> GetAsync<T>(string uri, Dictionary<string, string> additionalHeaders = null)
        {
            using (var request = new HttpRequestMessage(HttpMethod.Get, uri))
            {
                AddHeaders(request, additionalHeaders);
                return await EnviarAsync<T>(request).ConfigureAwait(false);
            }
        }

        public async Task<BillyResponse<Tout>> PostAsync<Tin, Tout>(string uri, Tin content, Dictionary<string, string> additionalHeaders = null) where Tin : class
        {
            using (var request = new HttpRequestMessage(HttpMethod.Post, uri))
            {
                AddHeaders(request, additionalHeaders);
                request.Content = new StringContent(JsonConvert.SerializeObject(content), Encoding.UTF8, "application/json");
                return await EnviarAsync<Tout>(request).ConfigureAwait(false);
            }
        }

        private static async Task<BillyResponse<T>> EnviarAsync<T>(HttpRequestMessage request)
        {
            using (HttpResponseMessage response = await httpClient.SendAsync(request).ConfigureAwait(false))
            {
                string responseBody = await response.Content.ReadAsStringAsync().ConfigureAwait(false);

                return new BillyResponse<T>()
                {
                    Response = JsonConvert.DeserializeObject<T>(responseBody),
                    Status = response.StatusCode
                };
            }
        }

        private static void AddHeaders(HttpRequestMessage request, Dictionary<string, string> additionalHeaders)
        {
            //No additional headers to be added
            if (additionalHeaders == null)
                return;

            foreach (KeyValuePair<string, string> current in additionalHeaders)
            {
                request.Headers.TryAddWithoutValidation(current.Key, current.Value);
            }
        }
    }
}
