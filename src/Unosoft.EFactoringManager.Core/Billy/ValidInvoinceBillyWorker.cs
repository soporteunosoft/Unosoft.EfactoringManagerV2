using Abp.Dependency;
using Abp.Threading.Timers;
using Microsoft.Extensions.Options;
using System.Collections.Generic;
using System.Threading.Tasks;
using Unosoft.EFactoringManager.BillyServices;
using Unosoft.EFactoringManager.BillyServices.Configuration;
using Unosoft.EFactoringManager.IRepositorios;
using Unosoft.EFactoringManager.TiposEventosRadian;

namespace Unosoft.EFactoringManager.Billy
{
    /// <summary>
    /// Worker de validación de facturas cargadas en Billy (Validando → Endosable / No endosable).
    /// Corre separado de ValidEndosoBillyWorker para que la cola de endosos no lo retrase.
    /// </summary>
    public class ValidInvoinceBillyWorker : BillyWorkerBase, ISingletonDependency
    {
        public ValidInvoinceBillyWorker(AbpAsyncTimer timer,
                                        IOptions<BillyConfiguration> billyConfiguration,
                                        BillyProcessManager billyProcessManager,
                                        TiposEventosRadianManager tiposEventosRadian,
                                        Titulos.TitulosManager titulosManager,
                                        ISolicitudesOperacionesRepositorio solicitudesOperacionesRepositorio,
                                        SolicitudesOperaciones.SolicitudesOperacionesManager solicitudesOperacionesManager
                                        ) : base(timer, billyConfiguration, billyProcessManager, tiposEventosRadian, titulosManager,
                                                 solicitudesOperacionesRepositorio, solicitudesOperacionesManager)
        {
        }

        protected override Task EjecutarPaso(BillyProxy proxy, List<Identity.TiposEventosRadian> eventosRadian)
        {
            return ValidarFacturasCargadas(proxy, eventosRadian);
        }
    }
}
