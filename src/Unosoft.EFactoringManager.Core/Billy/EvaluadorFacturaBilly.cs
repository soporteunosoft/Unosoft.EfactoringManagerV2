using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Unosoft.EFactoringManager.BillyServices.DTO;

namespace Unosoft.EFactoringManager.Billy
{
    /// <summary>
    /// Reglas de negocio sobre la factura que devuelve Billy. Sin dependencias (no consulta BD ni Billy)
    /// para que el worker solo orqueste y estas reglas se puedan probar de forma aislada.
    /// </summary>
    public static class EvaluadorFacturaBilly
    {
        #region Constantes
        /// <summary>Billy envía las fechas en formato dd/MM/yyyy (verificado en el log de producción).</summary>
        private const string FormatoFechaBilly = "dd/MM/yyyy";

        /// <summary>Estado de Billy de una factura cargada que NO está ofrecida en el mercado.</summary>
        private const string EstadoBillyVerificada = "Verificada";

        private static readonly string[] CodigosEndoso =
        {
            EFactoringManagerConsts.CodigosEventos.EndosoResponsabilidad,
            EFactoringManagerConsts.CodigosEventos.EndosoSinResponsabilidad,
            EFactoringManagerConsts.CodigosEventos.EndosoOrdinario
        };
        #endregion

        #region Resultados
        public enum ResultadoEndoso
        {
            /// <summary>La factura tiene evento de endoso: se marca como endosada.</summary>
            Endosada,
            /// <summary>La factura tiene un evento de rechazo: ya no se va a endosar.</summary>
            Rechazada,
            /// <summary>
            /// Billy no la puso en negociación (sigue "Verificada"), pero hoy ya cumple las condiciones
            /// para endosarse (p. ej. llegaron los eventos que faltaban): se puede volver a enviar a endoso.
            /// </summary>
            Reenviar,
            /// <summary>Aún no hay endoso: se vuelve a consultar en un ciclo posterior.</summary>
            Pendiente
        }

        public class ResultadoValidacion
        {
            public int Estado { get; set; }
            public string CodigoError { get; set; } = "";
            public string Mensaje { get; set; } = "";
        }
        #endregion

        #region Eventos
        public static HashSet<string> CodigosEventos(Attributes factura)
        {
            return new HashSet<string>((factura?.Events ?? new List<Event>())
                                        .Where(e => !string.IsNullOrEmpty(e.Code))
                                        .Select(e => e.Code));
        }

        /// <summary>
        /// El endoso se reconoce únicamente por el evento RADIAN (037/038/047).
        /// No se usa "tenedor != emisor": Billy cambia el tenedor al inversionista
        /// apenas la factura entra "En negociación", antes de que exista el endoso.
        /// </summary>
        public static bool TieneEventoEndoso(Attributes factura)
        {
            var codigos = CodigosEventos(factura);
            return CodigosEndoso.Any(codigos.Contains);
        }

        public static bool TieneEventoRechazo(Attributes factura, IEnumerable<Identity.TiposEventosRadian> eventosRadian)
        {
            var codigos = CodigosEventos(factura);
            return eventosRadian.Any(e => e.Rechazo && codigos.Contains(e.TipoEvento));
        }

        /// <summary>
        /// La factura está cargada en Billy pero no ofrecida en el mercado: estado "Verificada" y el tenedor
        /// sigue siendo el emisor. Pasa cuando la petición de endoso se hizo sin los eventos requeridos.
        /// </summary>
        public static bool EstaSinNegociar(Attributes factura)
        {
            return factura != null
                && string.Equals(factura.Status?.Trim(), EstadoBillyVerificada, StringComparison.OrdinalIgnoreCase)
                && factura.HolderIdNumber == factura.IssuerIdNumber;
        }

        public static bool TieneEventosObligatorios(Attributes factura, IEnumerable<Identity.TiposEventosRadian> eventosRadian)
        {
            var codigos = CodigosEventos(factura);
            return eventosRadian.Where(e => e.Obligatorio).All(e => codigos.Contains(e.TipoEvento));
        }
        #endregion

        #region Fechas
        public static DateTime? FechaExpiracion(Attributes factura)
        {
            if (DateTime.TryParseExact(factura?.Expiration, FormatoFechaBilly, CultureInfo.InvariantCulture,
                                       DateTimeStyles.None, out DateTime fecha))
                return fecha;

            return null;
        }
        #endregion

        #region Reglas
        /// <summary>Paso 3: ¿la factura enviada a endoso ya quedó endosada?</summary>
        public static ResultadoEndoso EvaluarEndoso(Attributes factura, IEnumerable<Identity.TiposEventosRadian> eventosRadian, int? tipoEndoso)
        {
            if (TieneEventoEndoso(factura))
                return ResultadoEndoso.Endosada;

            if (TieneEventoRechazo(factura, eventosRadian))
                return ResultadoEndoso.Rechazada;

            // Antes se enviaba a endoso sin los eventos; si ahora ya los tiene (y no está vencida para
            // el tipo de endoso), se puede volver a enviar: es lo que hoy hacen los usuarios a mano.
            if (EstaSinNegociar(factura) &&
                EvaluarEndosable(factura, eventosRadian, tipoEndoso).Estado == (int)EFactoringManagerConsts.EstadosTitulos.gEndosable)
                return ResultadoEndoso.Reenviar;

            return ResultadoEndoso.Pendiente;
        }

        /// <summary>Paso 1: ¿la factura cargada en Billy se puede endosar?</summary>
        public static ResultadoValidacion EvaluarEndosable(Attributes factura, IEnumerable<Identity.TiposEventosRadian> eventosRadian, int? tipoEndoso)
        {
            if (TieneEventoRechazo(factura, eventosRadian))
            {
                return new ResultadoValidacion
                {
                    Estado = (int)EFactoringManagerConsts.EstadosTitulos.gNoEndosable,
                    CodigoError = "Evento de rechazo",
                    Mensaje = "La factura posee algún evento que genera rechazo ante la Dian"
                };
            }

            if (!TieneEventosObligatorios(factura, eventosRadian))
            {
                return new ResultadoValidacion
                {
                    Estado = (int)EFactoringManagerConsts.EstadosTitulos.gNoEndosable,
                    CodigoError = "No Posee " + EFactoringManagerConsts.CodigosEventos.Acuse + " o " + EFactoringManagerConsts.CodigosEventos.Recibo,
                    Mensaje = "La factura no posee el evento " + EFactoringManagerConsts.CodigosEventos.Acuse + " Acuse de recibo de la Factura Electrónica de Venta o " + EFactoringManagerConsts.CodigosEventos.Recibo + " Recibo del bien o prestación del servicio"
                };
            }

            var fechaExpiracion = FechaExpiracion(factura);
            if (fechaExpiracion == null)
            {
                return new ResultadoValidacion
                {
                    Estado = (int)EFactoringManagerConsts.EstadosTitulos.gNoEndosable,
                    CodigoError = "Fecha de vencimiento inválida",
                    Mensaje = $"No fue posible interpretar la fecha de vencimiento enviada por Billy: '{factura?.Expiration}'"
                };
            }

            if (fechaExpiracion.Value < DateTime.Now && tipoEndoso != EFactoringManagerConsts.TipoEndoso.CesionOrdinaria)
            {
                return new ResultadoValidacion
                {
                    Estado = (int)EFactoringManagerConsts.EstadosTitulos.gNoEndosable,
                    CodigoError = "Factura Vencida",
                    Mensaje = "La Factura esta vencida y por ende solo se puede hacer ENDOSO EN CESIÓN ORDINARIA"
                };
            }

            return new ResultadoValidacion { Estado = (int)EFactoringManagerConsts.EstadosTitulos.gEndosable };
        }
        #endregion
    }
}
