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
    /// Worker de validación del endoso en Billy (EnProceso → Endosada / No endosada / sigue pendiente).
    /// Puede tardar varios minutos cuando hay muchas facturas represadas; por eso corre en su propio
    /// worker y no bloquea a ValidInvoinceBillyWorker.
    /// </summary>
    public class ValidEndosoBillyWorker : BillyWorkerBase, ISingletonDependency
    {
        public ValidEndosoBillyWorker(AbpAsyncTimer timer,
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
            return ValidarEndosos(proxy, eventosRadian);
        }
    }
}
