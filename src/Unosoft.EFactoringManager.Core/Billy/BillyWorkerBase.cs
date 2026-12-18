using Abp.Threading.BackgroundWorkers;
using Abp.Threading.Timers;
using Microsoft.Extensions.Options;
using Newtonsoft.Json;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Unosoft.EFactoringManager.BillyServices;
using Unosoft.EFactoringManager.BillyServices.Configuration;
using Unosoft.EFactoringManager.BillyServices.DTO;
using Unosoft.EFactoringManager.IRepositorios;
using Unosoft.EFactoringManager.TiposEventosRadian;
using static Unosoft.EFactoringManager.EFactoringManagerConsts;

namespace Unosoft.EFactoringManager.Billy
{
    /// <summary>
    /// Base de los workers periódicos del proceso Billy. Cada paso corre en su propio worker (timer y
    /// bandera de ejecución independientes) para que uno no bloquee al otro:
    ///  - ValidInvoinceBillyWorker → ValidarFacturasCargadas: facturas cargadas en Billy (Validando) → Endosable / No endosable.
    ///  - ValidEndosoBillyWorker   → ValidarEndosos: facturas enviadas a endoso (EnProceso) → Endosada / No endosada / sigue pendiente.
    /// Antes ambos pasos corrían en serie en el mismo ciclo y, con muchas facturas represadas en endoso,
    /// las facturas recién cargadas no cambiaban de estado hasta que terminaba la validación de endosos.
    ///
    /// Para soportar miles de facturas:
    ///  - Se toma un lote por ciclo (MaxFacturasPorCiclo) y se avanza con un cursor por Id que da la
    ///    vuelta al llegar al final: en ciclos sucesivos se revisa toda la cola, no siempre las mismas.
    ///  - Las consultas a Billy se hacen en paralelo (ConsultasParalelas).
    ///  - En la validación del endoso NO se modifica FechaProceso de las pendientes: conserva la fecha
    ///    de envío a endoso, que es la base del límite DiasMaximoValidacionEndoso.
    ///  - Cada factura se guarda en su propia unidad de trabajo: un error no revierte todo el ciclo.
    ///
    /// Versión V2 (.NET 9 / ABP 10): misma lógica que V1, sobre AsyncPeriodicBackgroundWorkerBase.
    /// </summary>
    public abstract class BillyWorkerBase : AsyncPeriodicBackgroundWorkerBase
    {
        #region Constantes
        private const int MaxFacturasPorCicloDefecto = 500;
        private const int ConsultasParalelasDefecto = 5;
        private const int DiasMaximoValidacionEndosoDefecto = 60;
        private const int HorasEntreReenviosEndosoDefecto = 24;
        private const int MaxReenviosEndosoDefecto = 3;
        private const string UsuarioProceso = "SERVBILLY";
        #endregion

        #region Atributos
        // 0 = libre, 1 = en ejecución. Evita que dos ticks del timer se solapen.
        private int _isRunning = 0;

        // Último Id procesado por cada paso: el siguiente ciclo continúa desde ahí (se reinicia al reiniciar la app).
        private readonly Dictionary<string, int> _cursores = new Dictionary<string, int>();

        private readonly BillyConfiguration _billyConfiguration;
        private readonly BillyProcessManager _billyProcessManager;
        private readonly TiposEventosRadianManager _tiposEventosRadian;
        private readonly Titulos.TitulosManager _titulosManager;
        private readonly ISolicitudesOperacionesRepositorio _solicitudesOperacionesRepositorio;
        private readonly SolicitudesOperaciones.SolicitudesOperacionesManager _solicitudesOperacionesManager;
        #endregion

        #region Tipos internos
        /// <summary>Resultado de consultar una factura en Billy (se obtiene en paralelo, fuera de la BD).</summary>
        protected class ConsultaBilly
        {
            public int IdProceso { get; set; }
            public string TipoDocumento { get; set; }
            public int IdOficina { get; set; }
            public int IdSolicitud { get; set; }
            public string Cufe { get; set; }
            public BillyResponse<EncontrarFacturaResponseDTO> Respuesta { get; set; }
            public Exception Error { get; set; }

            public Attributes Factura => Respuesta?.Response?.Data?.Attributes;
            public bool Exitosa => Error == null && Respuesta?.Status == HttpStatusCode.OK && Factura != null;
            public string Descripcion => $"Solicitud: {IdSolicitud} Proceso: {IdProceso} Cufe: {Cufe}";
        }

        /// <summary>Datos de la solicitud que necesitan las reglas (se cachean por ciclo).</summary>
        private class DatosSolicitud
        {
            public int? TipoEndoso { get; set; }
            public int TipoTasaInteres { get; set; }
            public float TasaInteresCliente { get; set; }
        }

        /// <summary>Control de reenvíos automáticos; se guarda en ProcesoEndosoBilly.JsonRequest.</summary>
        private class RegistroReenvioEndoso
        {
            public int Reenvios { get; set; }
            public DateTime? UltimoReenvio { get; set; }
            public double Tasa { get; set; }
            public string UltimaRespuesta { get; set; }
        }

        protected enum Resultado
        {
            Endosada,
            NoEndosada,
            Reenviada,
            ReenvioFallido,
            Endosable,
            NoEndosable,
            Pendiente,
            NoEncontrada,
            ErrorConsulta,
            Omitida,
            Error
        }
        #endregion

        #region Constructor de la clase
        protected BillyWorkerBase(AbpAsyncTimer timer,
                                  IOptions<BillyConfiguration> billyConfiguration,
                                  BillyProcessManager billyProcessManager,
                                  TiposEventosRadianManager tiposEventosRadian,
                                  Titulos.TitulosManager titulosManager,
                                  ISolicitudesOperacionesRepositorio solicitudesOperacionesRepositorio,
                                  SolicitudesOperaciones.SolicitudesOperacionesManager solicitudesOperacionesManager
                                  ) : base(timer)
        {
            _billyConfiguration = billyConfiguration.Value;
            Timer.Period = 1000 * 60 * Math.Max(1, _billyConfiguration.TimerPeriod);
            _billyProcessManager = billyProcessManager;
            _tiposEventosRadian = tiposEventosRadian;
            _titulosManager = titulosManager;
            _solicitudesOperacionesRepositorio = solicitudesOperacionesRepositorio;
            _solicitudesOperacionesManager = solicitudesOperacionesManager;
        }
        #endregion

        /// <summary>Paso que ejecuta este worker en cada ciclo (ValidarEndosos o ValidarFacturasCargadas).</summary>
        protected abstract Task EjecutarPaso(BillyProxy proxy, List<Identity.TiposEventosRadian> eventosRadian);

        // Sin [UnitOfWork]: cada factura se guarda en su propia unidad de trabajo (ver EnUnidadDeTrabajo).
        protected override async Task DoWorkAsync()
        {
            var nombreWorker = GetType().Name;

            if (Interlocked.CompareExchange(ref _isRunning, 1, 0) == 1)
            {
                Logger.Info($"{nombreWorker} ya está en ejecución, omitiendo este tick.");
                return;
            }

            try
            {
                if (string.IsNullOrWhiteSpace(_billyConfiguration.Token))
                    return;

                var cronometro = Stopwatch.StartNew();
                Logger.Info($"Inicio ciclo Billy ({nombreWorker}).");

                var proxy = new BillyProxy(_billyConfiguration.UrlBase, _billyConfiguration.Token, _billyConfiguration.Market);
                var eventosRadian = await EnUnidadDeTrabajo(() => _tiposEventosRadian.ObtenerTiposEventosRadian());
                Logger.Info($"{nombreWorker}: eventos RADIAN cargados en {cronometro.Elapsed:mm\\:ss\\.fff}.");

                await EjecutarPaso(proxy, eventosRadian);
            }
            catch (Exception ex)
            {
                Logger.Error($"Error en {nombreWorker}", ex);
            }
            finally
            {
                Interlocked.Exchange(ref _isRunning, 0);
            }
        }

        #region Paso: validación del endoso (EnProceso → Endosada / NoEndosada)
        protected Task ValidarEndosos(BillyProxy proxy, List<Identity.TiposEventosRadian> eventosRadian)
        {
            var solicitudes = new Dictionary<string, DatosSolicitud>();

            return ProcesarLote("ValidarEndosos",
                                (int)EstadosTitulos.gEnProceso,
                                _billyConfiguration.TimeValidateEndoso,
                                DiasMaximoValidacionEndoso,
                                proxy,
                                consulta => AplicarValidacionEndoso(proxy, consulta, eventosRadian, solicitudes));
        }

        private async Task<Resultado> AplicarValidacionEndoso(BillyProxy proxy,
                                                              ConsultaBilly consulta,
                                                              List<Identity.TiposEventosRadian> eventosRadian,
                                                              Dictionary<string, DatosSolicitud> solicitudes)
        {
            var proceso = await _billyProcessManager.GetPorId(consulta.IdProceso);

            // No se valida proceso.Estado: sp_ObtProcesoEndosoBilly selecciona por el estado del TÍTULO.
            if (proceso == null)
                return Resultado.Omitida;

            if (consulta.Respuesta?.Status == HttpStatusCode.NotFound)
            {
                await MarcarProceso(proceso, (int)EstadosTitulos.gError, Serializar(consulta.Respuesta));
                await MarcarTitulo(proceso.Cufe, (int)EstadosTitulos.gError, HttpStatusCode.NotFound.ToString(),
                                   "La factura no fue encontrada en Billy.");
                Logger.Warn($"Factura no encontrada en Billy. {consulta.Descripcion}");
                return Resultado.NoEncontrada;
            }

            if (!consulta.Exitosa)
                return await RegistrarErrorConsulta(proceso, consulta, actualizarProceso: false);

            var factura = consulta.Factura;
            Logger.Debug($"Detalle factura {consulta.Descripcion}: {Serializar(factura)}");

            var solicitud = ObtenerDatosSolicitud(proceso, solicitudes);

            switch (EvaluadorFacturaBilly.EvaluarEndoso(factura, eventosRadian, solicitud?.TipoEndoso))
            {
                case EvaluadorFacturaBilly.ResultadoEndoso.Endosada:
                    await MarcarEndosada(proceso, factura, consulta);
                    return Resultado.Endosada;

                case EvaluadorFacturaBilly.ResultadoEndoso.Rechazada:
                    await MarcarProceso(proceso, (int)EstadosTitulos.gNoEndosada, Serializar(consulta.Respuesta));
                    await MarcarTitulo(proceso.Cufe, (int)EstadosTitulos.gNoEndosada, "Evento de rechazo",
                                       "La factura tiene un evento de rechazo ante la Dian; el endoso no se completó.");
                    Logger.Info($"Factura con evento de rechazo, se marca No endosada. {consulta.Descripcion}");
                    return Resultado.NoEndosada;

                case EvaluadorFacturaBilly.ResultadoEndoso.Reenviar:
                    return await ReenviarEndoso(proxy, proceso, solicitud, consulta);

                default:
                    // Aún sin endoso: no se toca el proceso (FechaProceso conserva la fecha de envío a endoso).
                    return Resultado.Pendiente;
            }
        }

        private async Task MarcarEndosada(Identity.ProcesoEndosoBilly proceso, Attributes factura, ConsultaBilly consulta)
        {
            var titulo = await _titulosManager.ObtenerTituloPorCufe(proceso.Cufe);
            if (titulo == null)
            {
                // Se deja el proceso en EnProceso para no perder el endoso; se reintenta en el próximo ciclo.
                Logger.Warn($"Factura endosada en Billy pero el título no existe. {consulta.Descripcion}");
                return;
            }

            titulo.EstadoTitulo = (int)EstadosTitulos.gEndosada;
            titulo.Endoso = true;
            titulo.EndosadoA = factura.HolderName;
            titulo.MensajeProcesamiento = "";
            titulo.CodigoError = "";
            titulo.FecModifica = DateTime.Now;
            titulo.IdUsrMod = UsuarioProceso;
            await _titulosManager.UpdateTitulo(titulo);

            await MarcarProceso(proceso, (int)EstadosTitulos.gEndosada, Serializar(consulta.Respuesta));

            await _solicitudesOperacionesManager.ActualizarEstadoSolicitud(new Identity.SolicitudesOperaciones
            {
                TipoDocumento = proceso.TipoDocumento,
                IdOficina = (byte)proceso.IdOficina,   // en V2 SolicitudesOperaciones.IdOficina es byte
                IdSolicitud = proceso.IdSolicitud
            }, (int)EFactoringManagerConsts.EstadosSolicitudes.gEndosos, null);

            Logger.Info($"Título {titulo.IdTitulo} endosado a {factura.HolderName}. {consulta.Descripcion}");
        }

        /// <summary>
        /// Vuelve a pedir el endoso de una factura que Billy no puso en negociación porque, cuando se envió,
        /// le faltaban eventos que ya tiene. Automatiza lo que hoy hacen los usuarios (devolver el estado y
        /// reenviar), con un máximo de intentos y un tiempo mínimo entre ellos para no saturar Billy.
        /// </summary>
        private async Task<Resultado> ReenviarEndoso(BillyProxy proxy, Identity.ProcesoEndosoBilly proceso, DatosSolicitud solicitud, ConsultaBilly consulta)
        {
            if (!ReenviarEndosoAutomatico || solicitud == null)
                return Resultado.Pendiente;

            var registro = LeerRegistroReenvio(proceso);
            if (registro.Reenvios >= MaxReenviosEndoso)
                return Resultado.Pendiente;

            if (registro.UltimoReenvio.HasValue && registro.UltimoReenvio.Value > DateTime.Now.AddHours(-HorasEntreReenviosEndoso))
                return Resultado.Pendiente;

            var tasa = BillyProcessManager.CalcularTasaEndoso(solicitud.TipoTasaInteres, solicitud.TasaInteresCliente);

            BillyResponse<CargaRespondeDTO> respuesta = null;
            Exception error = null;
            try
            {
                respuesta = await proxy.EndosoFacturaCufe(proceso.Cufe, tasa);
            }
            catch (Exception ex)
            {
                error = ex;
            }

            // El intento cuenta aunque falle, para no repetirlo en cada ciclo.
            registro.Reenvios++;
            registro.UltimoReenvio = DateTime.Now;
            registro.Tasa = tasa;
            registro.UltimaRespuesta = error != null
                                        ? error.GetBaseException().Message
                                        : $"{respuesta?.Status} {ObtenerMensajeError(respuesta)}".Trim();
            proceso.JsonRequest = Serializar(registro);

            if (error == null && respuesta?.Status == HttpStatusCode.NoContent)
            {
                // Nueva petición de endoso: FechaProceso vuelve a contar desde hoy (igual que el reenvío manual).
                proceso.Estado = (int)EstadosTitulos.gEnProceso;
                proceso.FechaProceso = DateTime.Now;
                proceso.JsoResponse = Serializar(respuesta);
                await _billyProcessManager.Actualizar(proceso);

                Logger.Info($"Endoso reenviado automáticamente (intento {registro.Reenvios}). {consulta.Descripcion}");
                return Resultado.Reenviada;
            }

            // Se conserva FechaProceso: la factura sigue pendiente y se reintenta pasado HorasEntreReenviosEndoso.
            await _billyProcessManager.Actualizar(proceso);
            Logger.Warn($"Reenvío automático de endoso no aceptado por Billy (intento {registro.Reenvios}): " +
                        $"{registro.UltimaRespuesta}. {consulta.Descripcion}");
            return Resultado.ReenvioFallido;
        }

        private RegistroReenvioEndoso LeerRegistroReenvio(Identity.ProcesoEndosoBilly proceso)
        {
            if (string.IsNullOrWhiteSpace(proceso.JsonRequest))
                return new RegistroReenvioEndoso();

            try
            {
                return JsonConvert.DeserializeObject<RegistroReenvioEndoso>(proceso.JsonRequest) ?? new RegistroReenvioEndoso();
            }
            catch (JsonException)
            {
                return new RegistroReenvioEndoso();
            }
        }

        private static string ObtenerMensajeError(BillyResponse<CargaRespondeDTO> respuesta)
        {
            var error = respuesta?.Response?.Errors?.FirstOrDefault();
            return error == null ? "" : $"{error.Title} {error.Detail}".Trim();
        }
        #endregion

        #region Paso: validación de facturas cargadas (Validando → Endosable / NoEndosable)
        protected Task ValidarFacturasCargadas(BillyProxy proxy, List<Identity.TiposEventosRadian> eventosRadian)
        {
            var solicitudes = new Dictionary<string, DatosSolicitud>();

            return ProcesarLote("ValidarFacturasCargadas",
                                (int)EstadosTitulos.gValidando,
                                _billyConfiguration.TimeSearchBill,
                                0,  // sin límite de días
                                proxy,
                                consulta => AplicarValidacionFactura(consulta, eventosRadian, solicitudes));
        }

        private async Task<Resultado> AplicarValidacionFactura(ConsultaBilly consulta,
                                                               List<Identity.TiposEventosRadian> eventosRadian,
                                                               Dictionary<string, DatosSolicitud> solicitudes)
        {
            var proceso = await _billyProcessManager.GetPorId(consulta.IdProceso);

            // No se valida proceso.Estado: sp_ObtProcesoEndosoBilly selecciona por el estado del TÍTULO.
            if (proceso == null)
                return Resultado.Omitida;

            // Billy puede tardar en registrar la factura recién cargada: se reintenta en el próximo ciclo.
            if (!consulta.Exitosa)
                return await RegistrarErrorConsulta(proceso, consulta, actualizarProceso: true);

            var factura = consulta.Factura;
            Logger.Debug($"Detalle factura {consulta.Descripcion}: {Serializar(factura)}");

            var tipoEndoso = ObtenerDatosSolicitud(proceso, solicitudes)?.TipoEndoso ?? 0;
            var validacion = EvaluadorFacturaBilly.EvaluarEndosable(factura, eventosRadian, tipoEndoso);

            await MarcarProceso(proceso, validacion.Estado, Serializar(consulta.Respuesta));

            var titulo = await _titulosManager.ObtenerTituloPorCufe(proceso.Cufe);
            if (titulo != null)
                await ActualizarTituloValidado(titulo, validacion, factura);
            else
                Logger.Warn($"Título no encontrado al validar la factura. {consulta.Descripcion}");

            return validacion.Estado == (int)EstadosTitulos.gEndosable ? Resultado.Endosable : Resultado.NoEndosable;
        }

        private DatosSolicitud ObtenerDatosSolicitud(Identity.ProcesoEndosoBilly proceso, Dictionary<string, DatosSolicitud> solicitudes)
        {
            var clave = $"{proceso.TipoDocumento}|{proceso.IdOficina}|{proceso.IdSolicitud}";

            if (!solicitudes.TryGetValue(clave, out DatosSolicitud datos))
            {
                datos = _solicitudesOperacionesRepositorio.GetAll()
                                .Where(a => a.TipoDocumento == proceso.TipoDocumento &&
                                            a.IdOficina == proceso.IdOficina &&
                                            a.IdSolicitud == proceso.IdSolicitud)
                                .Select(a => new DatosSolicitud
                                {
                                    TipoEndoso = a.TipoEndoso,
                                    TipoTasaInteres = a.TipoTasaInteres,
                                    TasaInteresCliente = a.TasaInteresCliente
                                })
                                .FirstOrDefault();
                solicitudes[clave] = datos;
            }

            return datos;
        }

        private async Task ActualizarTituloValidado(Identity.Titulos titulo, EvaluadorFacturaBilly.ResultadoValidacion validacion, Attributes factura)
        {
            var codigos = EvaluadorFacturaBilly.CodigosEventos(factura);

            titulo.EstadoTitulo = validacion.Estado;
            titulo.Vencida = titulo.FecFinal < DateTime.Now;
            titulo.AcuseRecibo = codigos.Contains(CodigosEventos.Acuse);
            titulo.AceptacionTacita = codigos.Contains(CodigosEventos.AceptacionTacita);
            titulo.AceptacionExpresa = codigos.Contains(CodigosEventos.AceptacionExpresa);
            titulo.InscritaFEcomoTV = codigos.Contains(CodigosEventos.Inscripcion);
            // Endoso solo si existe el evento: el tenedor cambia en Billy al entrar "En negociación".
            titulo.Endoso = EvaluadorFacturaBilly.TieneEventoEndoso(factura);
            titulo.EndosadoA = titulo.Endoso ? factura.HolderName : "";
            titulo.MensajeProcesamiento = validacion.Mensaje;
            titulo.CodigoError = validacion.CodigoError;
            titulo.FecModifica = DateTime.Now;
            titulo.IdUsrMod = UsuarioProceso;
            await _titulosManager.UpdateTitulo(titulo);
        }
        #endregion

        #region Infraestructura del lote
        /// <summary>
        /// Flujo común de ambos pasos: obtener lote → consultar Billy en paralelo → aplicar cada resultado
        /// en su propia unidad de trabajo → registrar un resumen.
        /// </summary>
        private async Task ProcesarLote(string paso, int estado, int minutosEspera, int diasMaximos, BillyProxy proxy, Func<ConsultaBilly, Task<Resultado>> aplicar)
        {
            var cronometro = Stopwatch.StartNew();

            // El SP hace join con Titulos por CUFE: si un CUFE está en varios títulos, el mismo proceso viene repetido.
            var obtenidos = (await EnUnidadDeTrabajo(() => Task.FromResult(_billyProcessManager.GetByEstado(estado, DateTime.Now.AddMinutes(minutosEspera)))))
                                .GroupBy(p => p.Id)
                                .Select(g => g.First())
                                .ToList();

            var pendientes = diasMaximos > 0
                                ? obtenidos.Where(p => p.FechaProceso >= DateTime.Now.AddDays(-diasMaximos)).ToList()
                                : obtenidos;

            if (pendientes.Count == 0)
            {
                Logger.Info($"{paso}: sin facturas pendientes (SP devolvió {obtenidos.Count}).");
                return;
            }

            var lote = TomarLote(paso, pendientes);
            var tiempoSp = cronometro.Elapsed;

            Logger.Info($"{paso}: SP devolvió {obtenidos.Count} en {tiempoSp:mm\\:ss\\.fff}, {pendientes.Count} dentro del límite de días; " +
                        $"se consultan {lote.Count} en Billy ({ConsultasParalelas} en paralelo).");

            await ConsultarEnBilly(proxy, lote);
            var tiempoConsulta = cronometro.Elapsed - tiempoSp;

            var resumen = new Dictionary<Resultado, int>();
            foreach (var consulta in lote)
            {
                Resultado resultado;
                try
                {
                    resultado = await EnUnidadDeTrabajo(() => aplicar(consulta));
                }
                catch (Exception ex)
                {
                    resultado = Resultado.Error;
                    Logger.Error($"{paso}: error aplicando resultado. {consulta.Descripcion}", ex);
                }

                resumen[resultado] = resumen.TryGetValue(resultado, out int cantidad) ? cantidad + 1 : 1;
            }

            var tiempoGuardado = cronometro.Elapsed - tiempoSp - tiempoConsulta;
            Logger.Info($"{paso}: {lote.Count} procesadas en {cronometro.Elapsed:mm\\:ss} " +
                        $"(SP {tiempoSp:mm\\:ss}, Billy {tiempoConsulta:mm\\:ss}, guardado {tiempoGuardado:mm\\:ss}). " +
                        string.Join(", ", resumen.OrderBy(r => r.Key).Select(r => $"{r.Key}: {r.Value}")));
        }

        /// <summary>
        /// Toma hasta MaxFacturasPorCiclo procesos continuando desde el último Id procesado y dando la vuelta
        /// al llegar al final. Así, aunque haya miles pendientes, en ciclos sucesivos se revisan todos.
        /// </summary>
        private List<ConsultaBilly> TomarLote(string paso, List<Identity.ProcesoEndosoBilly> pendientes)
        {
            _cursores.TryGetValue(paso, out int ultimoId);

            var ordenados = pendientes.OrderBy(p => p.Id).ToList();
            var seleccion = ordenados.Where(p => p.Id > ultimoId)
                                     .Concat(ordenados.Where(p => p.Id <= ultimoId))
                                     .Take(MaxFacturasPorCiclo)
                                     .ToList();

            _cursores[paso] = seleccion.Last().Id;

            // El lote llegó al final de la cola y volvió al inicio: ya se revisaron todas las pendientes.
            if (ultimoId > 0 && seleccion.Any(p => p.Id <= ultimoId))
                Logger.Info($"{paso}: se completó una vuelta completa de la cola ({ordenados.Count} pendientes).");

            return seleccion.Select(p => new ConsultaBilly
                            {
                                IdProceso = p.Id,
                                TipoDocumento = p.TipoDocumento,
                                IdOficina = p.IdOficina,
                                IdSolicitud = p.IdSolicitud,
                                Cufe = p.Cufe
                            })
                            .ToList();
        }

        /// <summary>Consulta en Billy todas las facturas del lote, con un máximo de consultas simultáneas.</summary>
        private async Task ConsultarEnBilly(BillyProxy proxy, List<ConsultaBilly> lote)
        {
            using (var semaforo = new SemaphoreSlim(ConsultasParalelas))
            {
                var tareas = lote.Select(consulta => ConsultarAsync(proxy, consulta, semaforo)).ToArray();
                await Task.WhenAll(tareas);
            }
        }

        private static async Task ConsultarAsync(BillyProxy proxy, ConsultaBilly consulta, SemaphoreSlim semaforo)
        {
            await semaforo.WaitAsync().ConfigureAwait(false);
            try
            {
                consulta.Respuesta = await proxy.EncontrarFacturaCufe(consulta.Cufe).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                consulta.Error = ex;
            }
            finally
            {
                semaforo.Release();
            }
        }

        /// <summary>
        /// Error transitorio (timeout, 5xx, respuesta vacía): se conserva el estado y se reintenta en un
        /// ciclo posterior. Si actualizarProceso es true se guarda la respuesta y se mueve FechaProceso.
        /// </summary>
        private async Task<Resultado> RegistrarErrorConsulta(Identity.ProcesoEndosoBilly proceso, ConsultaBilly consulta, bool actualizarProceso)
        {
            var detalle = consulta.Error != null
                            ? consulta.Error.GetBaseException().Message
                            : $"Status: {consulta.Respuesta?.Status}";

            Logger.Warn($"Error consultando Billy, se reintentará. {consulta.Descripcion} : {detalle}");

            if (actualizarProceso)
                await MarcarProceso(proceso, proceso.Estado, consulta.Respuesta != null ? Serializar(consulta.Respuesta) : detalle);

            return Resultado.ErrorConsulta;
        }

        private async Task MarcarProceso(Identity.ProcesoEndosoBilly proceso, int estado, string respuesta)
        {
            proceso.Estado = estado;
            proceso.FechaProceso = DateTime.Now;
            proceso.JsoResponse = respuesta;
            await _billyProcessManager.Actualizar(proceso);
        }

        private async Task MarcarTitulo(string cufe, int estado, string codigoError, string mensaje)
        {
            var titulo = await _titulosManager.ObtenerTituloPorCufe(cufe);
            if (titulo == null)
                return;

            titulo.EstadoTitulo = estado;
            titulo.CodigoError = codigoError;
            titulo.MensajeProcesamiento = mensaje;
            titulo.FecModifica = DateTime.Now;
            titulo.IdUsrMod = UsuarioProceso;
            await _titulosManager.UpdateTitulo(titulo);
        }

        private async Task<T> EnUnidadDeTrabajo<T>(Func<Task<T>> accion)
        {
            using (var uow = UnitOfWorkManager.Begin())
            {
                var resultado = await accion();
                await uow.CompleteAsync();
                return resultado;
            }
        }

        private int MaxFacturasPorCiclo =>
            _billyConfiguration.MaxFacturasPorCiclo > 0 ? _billyConfiguration.MaxFacturasPorCiclo : MaxFacturasPorCicloDefecto;

        private int ConsultasParalelas =>
            _billyConfiguration.ConsultasParalelas > 0 ? _billyConfiguration.ConsultasParalelas : ConsultasParalelasDefecto;

        private int DiasMaximoValidacionEndoso =>
            _billyConfiguration.DiasMaximoValidacionEndoso > 0 ? _billyConfiguration.DiasMaximoValidacionEndoso : DiasMaximoValidacionEndosoDefecto;

        private bool ReenviarEndosoAutomatico => _billyConfiguration.ReenviarEndosoAutomatico ?? true;

        private int HorasEntreReenviosEndoso =>
            _billyConfiguration.HorasEntreReenviosEndoso > 0 ? _billyConfiguration.HorasEntreReenviosEndoso : HorasEntreReenviosEndosoDefecto;

        private int MaxReenviosEndoso =>
            _billyConfiguration.MaxReenviosEndoso > 0 ? _billyConfiguration.MaxReenviosEndoso : MaxReenviosEndosoDefecto;

        private static string Serializar(object valor) => JsonConvert.SerializeObject(valor);
        #endregion
    }
}
