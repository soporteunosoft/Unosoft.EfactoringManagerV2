using Abp.BackgroundJobs;
using Abp.Dependency;
using Abp.Domain.Uow;
using Microsoft.EntityFrameworkCore;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net;
using Unosoft.EFactoringManager.Billy.DTO;
using Unosoft.EFactoringManager.BillyServices;
using Unosoft.EFactoringManager.BillyServices.Configuration;
using Unosoft.EFactoringManager.BillyServices.DTO;
using Unosoft.EFactoringManager.Identity;
using Unosoft.EFactoringManager.IRepositorios;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Options;
using Newtonsoft.Json;

namespace Unosoft.EFactoringManager.Billy
{
    public class UploadInvoiceBillyJob : BackgroundJob<BillyJobArgs>, ITransientDependency
    {
        private readonly ISolicitudesOperacionesRepositorio _solicitudesOperacionesRepositorio;
        private readonly SolicitudesOperaciones.SolicitudesOperacionesManager _solicitudesOperaciones;
        private readonly Titulos.TitulosManager _titulosManager;
        private readonly BillyConfiguration _billyConfiguration;
        private readonly BillyProcessManager _billyProcessManager;
        private readonly IUnitOfWorkManager _unitOfWorkManager;
        public UploadInvoiceBillyJob(ISolicitudesOperacionesRepositorio solicitudesOperacionesRepositorio, Titulos.TitulosManager titulosManager,
                    SolicitudesOperaciones.SolicitudesOperacionesManager solicitudesOperaciones, BillyProcessManager billyProcessManager,
                    IOptions<BillyConfiguration> _settings, IUnitOfWorkManager unitOfWorkManager
            )
        {
            _solicitudesOperacionesRepositorio = solicitudesOperacionesRepositorio;
            _titulosManager = titulosManager;
            _solicitudesOperaciones = solicitudesOperaciones;
            _billyProcessManager = billyProcessManager;
            _billyConfiguration = _settings.Value;
            _unitOfWorkManager = unitOfWorkManager;
        }

        public override void Execute(BillyJobArgs args)
        {
            var solicitud = $"{args.TipoDocumento}-{args.IdOficina}-{args.IdSolicitud}";
            var cronometro = Stopwatch.StartNew();
            var resumen = new ResumenCarga();

            Logger.Info($"[CUFES-Billy] Job inicia. Solicitud {solicitud}.");

            // Unidad de trabajo explícita (antes [UnitOfWork]) para registrar en el log si falla el guardado final:
            // en ese caso no se guarda nada del job y ABP lo reintenta.
            using (var uow = _unitOfWorkManager.Begin())
            {
                EjecutarCarga(args, solicitud, resumen);

                try
                {
                    uow.Complete();
                }
                catch (Exception ex)
                {
                    Logger.Error($"[CUFES-Billy] Falló el guardado del job; no se guardó ningún cambio y ABP lo reintentará. " +
                                 $"Solicitud {solicitud}. {resumen}", ex);
                    throw;
                }
            }

            Logger.Info($"[CUFES-Billy] Job termina en {cronometro.ElapsedMilliseconds} ms. Solicitud {solicitud}. {resumen}");
        }

        private void EjecutarCarga(BillyJobArgs args, string solicitud, ResumenCarga resumen)
        {
            var solicitudOperacion = _solicitudesOperacionesRepositorio.GetAll()
                            .Include(s => s.DetalleSolicitudes)
                            .ThenInclude(d => d.Titulo)
                            .Include(s => s.DetalleSolicitudes)
                            .ThenInclude(d => d.Titulo.EstadosTitulos)
                            .Where(a => a.TipoDocumento == args.TipoDocumento && a.IdOficina == args.IdOficina && a.IdSolicitud == args.IdSolicitud)
                            .FirstOrDefault();

            if (solicitudOperacion == null)
            {
                Logger.Warn($"[CUFES-Billy] Solicitud {solicitud} no encontrada; no se carga nada.");
                return;
            }

            var titulos = solicitudOperacion.DetalleSolicitudes.Select(x => x.Titulo).ToList();
            Logger.Info($"[CUFES-Billy] Solicitud {solicitud}: estado {solicitudOperacion.EstadoSolicitud}, {titulos.Count} factura(s) en el detalle.");

            var proxy = new BillyProxy(_billyConfiguration.UrlBase, _billyConfiguration.Token, _billyConfiguration.Market);

            foreach (var titulo in titulos)
            {
                try
                {
                    if (titulo == null)
                    {
                        resumen.Omitidas++;
                        Logger.Warn($"[CUFES-Billy] Solicitud {solicitud}: detalle sin título asociado, se omite.");
                        continue;
                    }

                    var cufe = titulo.CufeTitulo;
                    var factura = $"Título {titulo.IdTitulo} (Cufe {cufe})";

                    // Se usa la columna y no la navegación EstadosTitulos, que puede venir nula.
                    if (titulo.EstadoTitulo == (int)EFactoringManagerConsts.EstadosTitulos.gEndosada)
                    {
                        resumen.Omitidas++;
                        Logger.Info($"[CUFES-Billy] Solicitud {solicitud}: {factura} ya endosada, se omite.");
                        continue;
                    }

                    if (string.IsNullOrWhiteSpace(cufe))
                        Logger.Warn($"[CUFES-Billy] Solicitud {solicitud}: {factura} sin CUFE; se envía igual a Billy.");

                    var cronometroFactura = Stopwatch.StartNew();
                    var cargaResponde = proxy.CargarFacturaCufe(cufe).GetAwaiter().GetResult();
                    Logger.Info($"[CUFES-Billy] Solicitud {solicitud}: {factura} estado previo {titulo.EstadoTitulo}, " +
                                $"Billy respondió {(int)cargaResponde.Status} {cargaResponde.Status} en {cronometroFactura.ElapsedMilliseconds} ms.");

                    var statusList = new List<HttpStatusCode>() {
                        HttpStatusCode.OK,
                        HttpStatusCode.NoContent,
                        HttpStatusCode.Conflict
                    };

                    if (statusList.Any(x => x == cargaResponde.Status))
                    {
                        _titulosManager.ActualizarEstadoTitulo(titulo, (int)EFactoringManagerConsts.EstadosTitulos.gValidando, null, solicitudOperacion).GetAwaiter().GetResult();  //Validando o Cargando la factura en el sistema de Billy
                        // Se busca por CUFE, igual que se inserta: buscar por CUDE generaba registros duplicados.
                        var proceso = _billyProcessManager.Get(args.TipoDocumento, args.IdOficina, args.IdSolicitud, titulo.CufeTitulo).GetAwaiter().GetResult();

                        if (proceso == null)
                        {
                            proceso = new ProcesoEndosoBilly()
                            {
                                Cufe = titulo.CufeTitulo,
                                FechaProceso = DateTime.Now,
                                IdOficina = args.IdOficina,
                                IdSolicitud = args.IdSolicitud,
                                TipoDocumento = args.TipoDocumento,
                                Estado = (int)EFactoringManagerConsts.EstadosTitulos.gValidando,
                                JsoResponse = JsonConvert.SerializeObject(cargaResponde.Response)

                            };
                            _billyProcessManager.Insertar(proceso).GetAwaiter().GetResult();
                        }
                        else
                        {
                            proceso.Estado = (int)EFactoringManagerConsts.EstadosTitulos.gValidando;
                            proceso.FechaProceso = DateTime.Now;
                            proceso.JsoResponse = JsonConvert.SerializeObject(cargaResponde.Response);
                            _billyProcessManager.Actualizar(proceso).GetAwaiter().GetResult();
                        }

                        resumen.Cargadas++;
                        Logger.Info($"[CUFES-Billy] Solicitud {solicitud}: {factura} cargada, queda en Validando " +
                                    $"(proceso Billy {(proceso.Id > 0 ? proceso.Id.ToString() : "nuevo")}).");
                    }
                    else
                    {
                        titulo.MensajeProcesamiento = ObtenerMensajeError(cargaResponde);
                        titulo.CodigoError = cargaResponde.Status.ToString();
                        titulo.EstadoTitulo = (int)EFactoringManagerConsts.EstadosTitulos.gError;
                        _titulosManager.ActualizarTitulo(titulo).GetAwaiter().GetResult();

                        var estadoSolicitud = cargaResponde.Status == HttpStatusCode.InternalServerError
                                                ? (int)EFactoringManagerConsts.EstadosSolicitudes.gInicial
                                                : (int)EFactoringManagerConsts.EstadosSolicitudes.gErrcufes;
                        _solicitudesOperaciones.ActualizarEstadoSolicitud(solicitudOperacion, estadoSolicitud, null).GetAwaiter().GetResult();

                        resumen.ConError++;
                        Logger.Warn($"[CUFES-Billy] Solicitud {solicitud}: {factura} rechazada por Billy, queda en Error: " +
                                    $"{titulo.MensajeProcesamiento}. La solicitud pasa a estado {estadoSolicitud}.");
                    }
                }
                catch (Exception ex)
                {
                    resumen.Excepciones++;
                    Logger.Error($"[CUFES-Billy] Error cargando factura en Billy; queda en Error y la solicitud vuelve a Inicial. " +
                                 $"Solicitud {solicitud}, Título {titulo?.IdTitulo} (Cufe {titulo?.CufeTitulo}).", ex);
                    MarcarErrorCarga(titulo, solicitudOperacion, ex);
                }
            }
        }

        private class ResumenCarga
        {
            public int Cargadas { get; set; }
            public int ConError { get; set; }
            public int Excepciones { get; set; }
            public int Omitidas { get; set; }

            public override string ToString() =>
                $"Cargadas: {Cargadas}, rechazadas por Billy: {ConError}, con excepción: {Excepciones}, omitidas: {Omitidas}.";
        }

        /// <summary>
        /// La factura quedó en Validando al pulsar CUFES: si la carga falla por una excepción (timeout, Billy caído…)
        /// se marca en Error con el motivo, para que no quede en Validando sin haberse cargado, y la solicitud vuelve
        /// a Inicial (igual que con un 500 de Billy) para poder reintentar desde el botón CUFES.
        /// </summary>
        private void MarcarErrorCarga(Identity.Titulos titulo, Identity.SolicitudesOperaciones solicitudOperacion, Exception ex)
        {
            if (titulo == null)
                return;

            try
            {
                var mensaje = $"Error cargando la factura en Billy: {ex.GetBaseException().Message}";
                titulo.MensajeProcesamiento = mensaje.Length > 500 ? mensaje.Substring(0, 500) : mensaje;
                titulo.CodigoError = "EXCEPCION";
                titulo.EstadoTitulo = (int)EFactoringManagerConsts.EstadosTitulos.gError;
                _titulosManager.ActualizarTitulo(titulo).GetAwaiter().GetResult();
                _solicitudesOperaciones.ActualizarEstadoSolicitud(solicitudOperacion, (int)EFactoringManagerConsts.EstadosSolicitudes.gInicial, null).GetAwaiter().GetResult();
            }
            catch (Exception exMarcar)
            {
                Logger.Error($"No se pudo marcar en error la factura. Cufe: {titulo.CufeTitulo}", exMarcar);
            }
        }

        private static string ObtenerMensajeError(BillyResponse<CargaRespondeDTO> respuesta)
        {
            var error = respuesta?.Response?.Errors?.FirstOrDefault();
            if (error == null)
                return $"Error cargando la factura en Billy (Status: {respuesta?.Status}).";

            return $"{error.Title} {error.Detail}".Trim();
        }

    }
}
