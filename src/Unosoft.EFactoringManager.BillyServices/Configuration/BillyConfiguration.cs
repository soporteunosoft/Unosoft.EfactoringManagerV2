using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace Unosoft.EFactoringManager.BillyServices.Configuration
{
    public class BillyConfiguration
    {
        public string UrlBase { get; set; }
        public string Token { get; set; }
        public string Market { get; set; }
        public int TimerPeriod { get; set; }
        public int TimeSearchBill { get; set; }
        public int TimeValidateEndoso { get; set; }
        public List<string> ScheduleValidEndorsementList { get; set; }

        /// <summary>Máximo de facturas que el worker consulta en Billy por ciclo (0 = valor por defecto).</summary>
        public int MaxFacturasPorCiclo { get; set; }

        /// <summary>Consultas simultáneas a Billy (0 = valor por defecto).</summary>
        public int ConsultasParalelas { get; set; }

        /// <summary>Días máximos (desde el envío a endoso) que se sigue validando una factura (0 = valor por defecto).</summary>
        public int DiasMaximoValidacionEndoso { get; set; }

        /// <summary>
        /// Reenvía a endoso las facturas que Billy no puso en negociación ("Verificada") y que ya tienen
        /// los eventos requeridos. Si no se configura, queda activo.
        /// </summary>
        public bool? ReenviarEndosoAutomatico { get; set; }

        /// <summary>Horas mínimas entre reenvíos automáticos de la misma factura (0 = valor por defecto).</summary>
        public int HorasEntreReenviosEndoso { get; set; }

        /// <summary>Máximo de reenvíos automáticos por factura (0 = valor por defecto).</summary>
        public int MaxReenviosEndoso { get; set; }
    }
}
