using AppFletesMueve.Api.Data;
using AppFletesMueve.Api.Dtos;
using AppFletesMueve.Api.Models;
using AppFletesMueve.Api.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Logging;
using Microsoft.EntityFrameworkCore;
using AppFletesMueve.Api.Middleware;
using System.Security.Cryptography;

namespace AppFletesMueve.Api.Controllers
{
    [ApiController]
    [Route("api/[controller]")]
    public class SolicitudesFleteController : ControllerBase
    {
        private const double RadioLlegadaOrigenMetros = 100;
        private const int MaximosIntentosPinSeguridad = 4;
        private readonly MueveDbContext _context;
        private readonly ICalculadoraTarifas _tarifas;
        private readonly IHubContext<AppFletesMueve.Api.Hubs.SolicitudesHub> _hub;
        private readonly ILogger<SolicitudesFleteController> _logger;
        private readonly IPromocionesService _promociones;

        public SolicitudesFleteController(MueveDbContext context, ICalculadoraTarifas tarifas,
            IHubContext<AppFletesMueve.Api.Hubs.SolicitudesHub> hub,
            ILogger<SolicitudesFleteController> logger,
            IPromocionesService promociones)
        {
            _context = context;
            _tarifas = tarifas;
            _hub = hub;
            _logger = logger;
            _promociones = promociones;
        }

        [HttpPost]
        public async Task<ActionResult<SolicitudFleteDto>> Crear(CrearSolicitudFleteDto dto)
        {
            if (!SesionActual.EsUsuarioActual(HttpContext, dto.ClienteId))
                return Forbid();

            var cliente = await _context.Usuarios.FindAsync(dto.ClienteId);
            if (cliente is null)
                return NotFound(new { mensaje = "El cliente no existe" });
            if (!string.Equals(cliente.TipoUsuario, "CLIENTE", StringComparison.Ordinal))
                return Forbid();

            // Un cliente solo puede tener un viaje activo a la vez
            var yaTieneViaje = await _context.SolicitudesFlete.AnyAsync(s =>
                s.ClienteId == dto.ClienteId &&
                (s.Estado == EstadoSolicitud.Pendiente || EstadosViaje.Activos.Contains(s.Estado)));
            if (yaTieneViaje)
                return Conflict(new { mensaje = "Ya tenés un viaje en curso. Cancelalo o esperá a que termine para pedir otro." });

            var tipoCargaIds = dto.Cargas.Select(c => c.TipoCargaId).ToList();
            var tiposCarga = await _context.TiposCarga
                .Where(t => tipoCargaIds.Contains(t.TipoCargaId))
                .ToDictionaryAsync(t => t.TipoCargaId);

            if (tiposCarga.Count != tipoCargaIds.Distinct().Count())
                return BadRequest(new { mensaje = "Hay un tipo de carga inválido" });

            var cargas = dto.Cargas.Select(c =>
            {
                var tipo = tiposCarga[c.TipoCargaId];
                return new SolicitudCarga
                {
                    TipoCargaId = c.TipoCargaId,
                    Cantidad = c.Cantidad,
                    PesoKg = tipo.PesoEstimadoKg * c.Cantidad,
                    VolumenM3 = tipo.VolumenEstimadoM3 * c.Cantidad
                };
            }).ToList();

            var pesoTotal = cargas.Sum(c => c.PesoKg);
            var volumenTotal = cargas.Sum(c => c.VolumenM3);

            var perfil = _tarifas.ObtenerPerfil(dto.TipoVehiculo);
            if (pesoTotal > perfil.CapacidadKg || volumenTotal > perfil.CapacidadM3)
                return BadRequest(new { mensaje = "La carga no entra en el vehículo elegido" });

            var precio = _tarifas.Calcular(dto.DistanciaKm, pesoTotal, dto.TipoServicio, dto.TipoVehiculo);
            var promocion = await _promociones.ObtenerPrimerViajeAsync(cliente);
            var descuento = promocion.Disponible ? _promociones.CalcularDescuentoPrimerViaje(precio) : 0m;

            var pinSeguridad = RandomNumberGenerator.GetInt32(0, 1000).ToString("D3");
            var solicitud = new SolicitudFlete
            {
                ClienteId = dto.ClienteId,
                TipoServicio = dto.TipoServicio,
                FechaProgramada = dto.FechaProgramada?.ToUniversalTime(),
                DireccionOrigen = dto.DireccionOrigen.Trim(),
                LatitudOrigen = dto.LatitudOrigen,
                LongitudOrigen = dto.LongitudOrigen,
                DireccionDestino = dto.DireccionDestino.Trim(),
                LatitudDestino = dto.LatitudDestino,
                LongitudDestino = dto.LongitudDestino,
                DistanciaKm = dto.DistanciaKm,
                Precio = precio,
                PrecioCliente = precio - descuento,
                DescuentoPromocional = descuento,
                PromocionAplicada = descuento > 0 ? "PRIMER_FLETE_50" : null,
                Estado = EstadoSolicitud.Pendiente,
                Cargas = cargas,
                TipoVehiculo = dto.TipoVehiculo,
                PinSeguridadHash = BCrypt.Net.BCrypt.HashPassword(pinSeguridad),
            };

            _context.SolicitudesFlete.Add(solicitud);
            try
            {
                await _context.SaveChangesAsync();
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error guardando nueva solicitud. Payload: {@dto}", dto);
                throw;
            }

            var resultado = await ObtenerDto(solicitud.SolicitudFleteId);

            // Avisar solo a los conductores en servicio con ese tipo de vehículo
            try
            {
                await _hub.Clients.Group($"drivers-{solicitud.TipoVehiculo}").SendAsync("NuevaSolicitud", resultado);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "No se pudo notificar nueva solicitud por SignalR");
            }

            // El PIN solo se entrega por HTTPS a quien creó el viaje; nunca por SignalR.
            resultado!.PinSeguridad = pinSeguridad;

            return CreatedAtAction(nameof(ObtenerPorId),
                new { id = solicitud.SolicitudFleteId }, resultado);
        }

        [HttpGet("{id:int}")]
        public async Task<ActionResult<SolicitudFleteDto>> ObtenerPorId(int id)
        {
            if (!await PuedeAccederSolicitudAsync(id))
                return Forbid();
            var dto = await ObtenerDto(id);
            return dto is null ? NotFound() : Ok(dto);
        }

        // Lo que un conductor ve para elegir qué aceptar (opcionalmente filtrado por tipo de vehículo)
        [HttpGet("pendientes")]
        public async Task<ActionResult<IEnumerable<SolicitudFleteDto>>> ListarPendientes([FromQuery] TipoVehiculo? tipo)
        {
            if (!await EsConductorActualAsync())
                return Forbid();
            var query = _context.SolicitudesFlete
                .Where(s => s.Estado == EstadoSolicitud.Pendiente);

            if (tipo.HasValue)
                query = query.Where(s => s.TipoVehiculo == tipo.Value);

            var ids = await query
                .OrderBy(s => s.FechaSolicitud)
                .Select(s => s.SolicitudFleteId)
                .ToListAsync();

            var resultado = new List<SolicitudFleteDto>();
            foreach (var id in ids)
            {
                var dto = await ObtenerDto(id);
                if (dto is not null) resultado.Add(dto);
            }
            return Ok(resultado);
        }

        // Historial de un cliente
        [HttpGet("cliente/{clienteId:int}")]
        public async Task<ActionResult<IEnumerable<SolicitudFleteDto>>> ListarPorCliente(
            int clienteId, DateTime? desde = null, DateTime? hasta = null)
        {
            if (!EsUsuarioActual(clienteId))
                return Forbid();

            if (!TryObtenerRangoHistorial(desde, hasta, out var inicio, out var finExclusivo, out var error))
                return BadRequest(new { mensaje = error });

            var ids = await _context.SolicitudesFlete
                .Where(s => s.ClienteId == clienteId &&
                            s.FechaSolicitud >= inicio && s.FechaSolicitud < finExclusivo)
                .OrderByDescending(s => s.FechaSolicitud)
                .Take(100)
                .Select(s => s.SolicitudFleteId)
                .ToListAsync();

            var resultado = new List<SolicitudFleteDto>();
            foreach (var id in ids)
            {
                var dto = await ObtenerDto(id);
                if (dto is not null) resultado.Add(dto);
            }
            return Ok(resultado);
        }

        // Historial de un conductor. Solo puede consultarlo el usuario dueño del perfil.
        [HttpGet("conductor/{conductorId:int}")]
        public async Task<ActionResult<IEnumerable<SolicitudFleteDto>>> ListarPorConductor(
            int conductorId, DateTime? desde = null, DateTime? hasta = null)
        {
            var conductor = await _context.Conductores
                .AsNoTracking()
                .FirstOrDefaultAsync(c => c.ConductorId == conductorId);
            if (conductor is null)
                return NotFound();
            if (!EsUsuarioActual(conductor.UsuarioId))
                return Forbid();

            if (!TryObtenerRangoHistorial(desde, hasta, out var inicio, out var finExclusivo, out var error))
                return BadRequest(new { mensaje = error });

            var ids = await _context.SolicitudesFlete
                .Where(s => s.ConductorId == conductorId &&
                            s.FechaSolicitud >= inicio && s.FechaSolicitud < finExclusivo)
                .OrderByDescending(s => s.FechaSolicitud)
                .Take(100)
                .Select(s => s.SolicitudFleteId)
                .ToListAsync();

            var resultado = new List<SolicitudFleteDto>();
            foreach (var id in ids)
            {
                var dto = await ObtenerDto(id);
                if (dto is not null) resultado.Add(dto);
            }
            return Ok(resultado);
        }

        // Viaje activo del cliente (pendiente o ya aceptado y sin terminar)
        [HttpGet("cliente/{clienteId:int}/activa")]
        public async Task<ActionResult<SolicitudFleteDto>> ObtenerActivaPorCliente(int clienteId)
        {
            if (!EsUsuarioActual(clienteId))
                return Forbid();
            var id = await _context.SolicitudesFlete
                .Where(s => s.ClienteId == clienteId &&
                    (s.Estado == EstadoSolicitud.Pendiente || EstadosViaje.Activos.Contains(s.Estado)))
                .OrderByDescending(s => s.FechaSolicitud)
                .Select(s => s.SolicitudFleteId)
                .FirstOrDefaultAsync();

            if (id == 0) return NotFound();

            var dto = await ObtenerDto(id);
            return dto is null ? NotFound() : Ok(dto);
        }

        [HttpPut("{id:int}/aceptar")]
        public async Task<ActionResult<SolicitudFleteDto>> Aceptar(int id, AceptarSolicitudDto dto)
        {
            var solicitud = await _context.SolicitudesFlete.FindAsync(id);
            if (solicitud is null)
                return NotFound();

            if (solicitud.Estado != EstadoSolicitud.Pendiente)
                return Conflict(new { mensaje = "La solicitud ya no está pendiente" });

            var conductor = await _context.Conductores.FindAsync(dto.ConductorId);
            if (conductor is null || !conductor.Disponible)
                return Conflict(new { mensaje = "Iniciá el servicio para poder aceptar viajes" });
            if (!EsUsuarioActual(conductor.UsuarioId))
                return Forbid();

            var vehiculo = await _context.Vehiculos
                .FirstOrDefaultAsync(v => v.VehiculoId == dto.VehiculoId
                    && v.ConductorId == dto.ConductorId);
            if (vehiculo is null)
                return BadRequest(new { mensaje = "El vehículo no pertenece a ese conductor" });

            if (vehiculo.TipoVehiculo != solicitud.TipoVehiculo)
                return Conflict(new { mensaje = $"Esta solicitud pide un vehículo tipo {solicitud.TipoVehiculo}" });

            if (!vehiculo.Disponible)
                return Conflict(new { mensaje = "El vehículo no está disponible" });

            solicitud.ConductorId = dto.ConductorId;
            solicitud.VehiculoId = dto.VehiculoId;
            solicitud.Estado = EstadoSolicitud.Aceptada;
            vehiculo.Disponible = false;

            try
            {
                await _context.SaveChangesAsync();
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error al aceptar solicitud {SolicitudId} con payload {@dto}", id, dto);
                throw;
            }

            var resultadoDto = await ObtenerDto(id);
            try
            {
                // Al cliente (y al conductor) que están en el grupo de la solicitud
                await _hub.Clients.Group($"solicitud-{id}").SendAsync("SolicitudAceptada", resultadoDto);

                // A los demás conductores: la solicitud ya no está disponible
                await _hub.Clients.Group($"drivers-{solicitud.TipoVehiculo}").SendAsync("SolicitudTomada", id);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "No se pudo notificar la aceptación de la solicitud {SolicitudId}", id);
            }

            return Ok(resultadoDto);
        }

        // ===================== ETAPAS DEL VIAJE =====================

        // Aceptada -> EnOrigen: el conductor llegó a donde está la carga (empieza la espera de carga)
        [HttpPut("{id:int}/llegue-origen")]
        public async Task<ActionResult<SolicitudFleteDto>> LlegueOrigen(int id, ConfirmarLlegadaDto dto)
        {
            var solicitud = await _context.SolicitudesFlete.FindAsync(id);
            if (solicitud is null)
                return NotFound();
            if (!await EsConductorActualAsync(solicitud.ConductorId))
                return Forbid();
            if (solicitud.Estado != EstadoSolicitud.Aceptada)
                return Conflict(new { mensaje = "El viaje no está en la etapa esperada. Actualizá la pantalla." });

            var conductor = solicitud.ConductorId is int conductorId
                ? await _context.Conductores.FindAsync(conductorId)
                : null;

            // Las coordenadas predeterminadas (0, 0) indican que aún no llegó una
            // ubicación válida desde la aplicación del conductor.
            if (conductor is null || (conductor.Latitud == 0 && conductor.Longitud == 0))
                return Conflict(new { mensaje = "No pudimos confirmar tu ubicación. Activá el GPS e intentá de nuevo." });

            var distanciaMetros = DistanciaEnMetros(
                conductor.Latitud, conductor.Longitud,
                solicitud.LatitudOrigen, solicitud.LongitudOrigen);

            if (distanciaMetros > RadioLlegadaOrigenMetros)
                return Conflict(new
                {
                    mensaje = $"Todavía no llegaste al punto de recogida. Estás a {Math.Ceiling(distanciaMetros):N0} m.",
                    distanciaMetros = Math.Ceiling(distanciaMetros)
                });

            if (solicitud.PinSeguridadBloqueadoUtc.HasValue)
                return Conflict(new { mensaje = "El PIN de seguridad fue bloqueado por demasiados intentos. El cliente debe cancelar y crear una nueva solicitud." });

            var pin = dto.PinSeguridad?.Trim() ?? string.Empty;
            if (string.IsNullOrWhiteSpace(solicitud.PinSeguridadHash) ||
                !BCrypt.Net.BCrypt.Verify(pin, solicitud.PinSeguridadHash))
            {
                solicitud.IntentosPinSeguridad++;
                var restantes = MaximosIntentosPinSeguridad - solicitud.IntentosPinSeguridad;
                if (restantes <= 0)
                {
                    solicitud.PinSeguridadBloqueadoUtc = DateTime.UtcNow;
                    await _context.SaveChangesAsync();
                    return Conflict(new { mensaje = "PIN incorrecto. Alcanzaste el máximo de 4 intentos; el PIN quedó bloqueado." });
                }

                await _context.SaveChangesAsync();
                return Conflict(new { mensaje = $"PIN incorrecto. Te quedan {restantes} intento{(restantes == 1 ? string.Empty : "s")}." });
            }

            solicitud.PinSeguridadValidado = true;
            await _context.SaveChangesAsync();

            return await AvanzarEtapa(id, EstadoSolicitud.Aceptada, EstadoSolicitud.EnOrigen,
                s => s.LlegadaOrigenUtc = DateTime.UtcNow);
        }

        // EnOrigen -> EnCurso: terminó la carga y sale hacia el destino
        [HttpPut("{id:int}/iniciar")]
        public Task<ActionResult<SolicitudFleteDto>> IniciarViaje(int id) =>
            AvanzarEtapa(id, EstadoSolicitud.EnOrigen, EstadoSolicitud.EnCurso,
                s => s.InicioViajeUtc = DateTime.UtcNow);

        // EnCurso -> EnDestino: llegó al destino (empieza la espera de descarga)
        [HttpPut("{id:int}/llegue-destino")]
        public Task<ActionResult<SolicitudFleteDto>> LlegueDestino(int id) =>
            AvanzarEtapa(id, EstadoSolicitud.EnCurso, EstadoSolicitud.EnDestino,
                s => s.LlegadaDestinoUtc = DateTime.UtcNow);

        [HttpPut("{id:int}/cancelar")]
        public async Task<ActionResult<SolicitudFleteDto>> Cancelar(int id, CancelarSolicitudDto dto)
        {
            var solicitud = await _context.SolicitudesFlete.FindAsync(id);
            if (solicitud is null)
                return NotFound();
            if (!await PuedeCancelarAsync(solicitud, dto.CanceladoPor))
                return Forbid();

            if (solicitud.Estado is EstadoSolicitud.Completada or EstadoSolicitud.Cancelada)
                return Conflict(new { mensaje = "La solicitud ya está cerrada" });

            if (dto.CanceladoPor == QuienCancela.Conductor && solicitud.Estado == EstadoSolicitud.Pendiente)
                return BadRequest(new { mensaje = "Un conductor solo puede cancelar un viaje que ya aceptó" });

            // El vehículo queda libre (el conductor sigue en servicio si no lo detiene)
            if (solicitud.VehiculoId.HasValue)
            {
                var vehiculo = await _context.Vehiculos.FindAsync(solicitud.VehiculoId.Value);
                if (vehiculo is not null) vehiculo.Disponible = true;
            }

            // Registro de la cancelación, para el puntaje a futuro
            solicitud.CanceladaPor = dto.CanceladoPor.ToString();
            solicitud.MotivoCancelacion = dto.Motivo.Trim();
            solicitud.CanceladaEnEtapa = solicitud.Estado.ToString();
            solicitud.CanceladaUtc = DateTime.UtcNow;
            solicitud.Estado = EstadoSolicitud.Cancelada;

            await _context.SaveChangesAsync();

            var resultadoDto = await ObtenerDto(id);
            try
            {
                // Al otro participante del viaje (y a otros dispositivos de la misma cuenta)
                await _hub.Clients.Group($"solicitud-{id}").SendAsync("SolicitudCancelada", resultadoDto);

                // A los conductores que todavía la ven como pendiente
                await _hub.Clients.Group($"drivers-{solicitud.TipoVehiculo}").SendAsync("SolicitudTomada", id);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "No se pudo notificar la cancelación de la solicitud {SolicitudId}", id);
            }

            return Ok(resultadoDto);
        }

        [HttpGet("conductor/{conductorId:int}/activa")]
        public async Task<ActionResult<SolicitudFleteDto>> ObtenerActivaPorConductor(int conductorId)
        {
            var conductor = await _context.Conductores.AsNoTracking().FirstOrDefaultAsync(c => c.ConductorId == conductorId);
            if (conductor is null) return NotFound();
            if (!EsUsuarioActual(conductor.UsuarioId)) return Forbid();

            var id = await _context.SolicitudesFlete
                .Where(s => s.ConductorId == conductorId && EstadosViaje.Activos.Contains(s.Estado))
                .OrderByDescending(s => s.FechaSolicitud)
                .Select(s => s.SolicitudFleteId)
                .FirstOrDefaultAsync();

            if (id == 0) return NotFound();

            var dto = await ObtenerDto(id);
            return dto is null ? NotFound() : Ok(dto);
        }

        // EnDestino -> Completada: terminó la descarga
        [HttpPut("{id:int}/completar")]
        public async Task<ActionResult<SolicitudFleteDto>> Completar(int id)
        {
            var solicitud = await _context.SolicitudesFlete.FindAsync(id);
            if (solicitud is null)
                return NotFound();
            if (!await EsConductorActualAsync(solicitud.ConductorId))
                return Forbid();

            if (solicitud.Estado != EstadoSolicitud.EnDestino)
                return Conflict(new { mensaje = "Todavía no llegaste al destino" });

            if (solicitud.VehiculoId.HasValue)
            {
                var vehiculo = await _context.Vehiculos.FindAsync(solicitud.VehiculoId.Value);
                if (vehiculo is not null) vehiculo.Disponible = true;
            }

            solicitud.Estado = EstadoSolicitud.Completada;
            solicitud.FinalizadoUtc = DateTime.UtcNow;
            await _context.SaveChangesAsync();

            var resultadoDto = await ObtenerDto(id);
            try
            {
                await _hub.Clients.Group($"solicitud-{id}").SendAsync("SolicitudCompletada", resultadoDto);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "No se pudo notificar la finalización de la solicitud {SolicitudId}", id);
            }

            return Ok(resultadoDto);
        }

        private async Task<ActionResult<SolicitudFleteDto>> AvanzarEtapa(
            int id, EstadoSolicitud desde, EstadoSolicitud hacia, Action<SolicitudFlete> marcar)
        {
            var solicitud = await _context.SolicitudesFlete.FindAsync(id);
            if (solicitud is null)
                return NotFound();
            if (!await EsConductorActualAsync(solicitud.ConductorId))
                return Forbid();

            if (solicitud.Estado != desde)
                return Conflict(new { mensaje = "El viaje no está en la etapa esperada. Actualizá la pantalla." });

            solicitud.Estado = hacia;
            marcar(solicitud);
            await _context.SaveChangesAsync();

            var resultadoDto = await ObtenerDto(id);
            try
            {
                await _hub.Clients.Group($"solicitud-{id}").SendAsync("EtapaActualizada", resultadoDto);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "No se pudo notificar la etapa de la solicitud {SolicitudId}", id);
            }

            return Ok(resultadoDto);
        }

        private static double DistanciaEnMetros(double latitud1, double longitud1, double latitud2, double longitud2)
        {
            const double radioTierraMetros = 6_371_000;
            var dLatitud = GradosARadianes(latitud2 - latitud1);
            var dLongitud = GradosARadianes(longitud2 - longitud1);
            var a = Math.Pow(Math.Sin(dLatitud / 2), 2)
                    + Math.Cos(GradosARadianes(latitud1)) * Math.Cos(GradosARadianes(latitud2))
                    * Math.Pow(Math.Sin(dLongitud / 2), 2);
            return radioTierraMetros * 2 * Math.Atan2(Math.Sqrt(a), Math.Sqrt(1 - a));
        }

        private static double GradosARadianes(double grados) => grados * Math.PI / 180;

        private static bool TryObtenerRangoHistorial(
            DateTime? desde,
            DateTime? hasta,
            out DateTime inicio,
            out DateTime finExclusivo,
            out string? error)
        {
            var hoy = DateTime.UtcNow.Date;
            var minimo = hoy.AddDays(-89);
            inicio = DateTime.SpecifyKind(desde?.Date ?? hoy.AddDays(-13), DateTimeKind.Utc);
            var finInclusivo = DateTime.SpecifyKind(hasta?.Date ?? hoy, DateTimeKind.Utc);
            finExclusivo = finInclusivo.AddDays(1);
            error = null;

            if (inicio > finInclusivo)
            {
                error = "La fecha inicial no puede ser posterior a la fecha final.";
                return false;
            }

            if (inicio < minimo || finInclusivo > hoy || (finInclusivo - inicio).TotalDays > 89)
            {
                error = "Podés consultar hasta los últimos 90 días.";
                return false;
            }

            return true;
        }

        private async Task<SolicitudFleteDto?> ObtenerDto(int id)
        {
            var s = await _context.SolicitudesFlete
                .AsNoTracking()
                .Include(x => x.Cliente)
                .Include(x => x.Conductor).ThenInclude(c => c!.Usuario)
                .Include(x => x.Vehiculo)
                .Include(x => x.Cargas)
                    .ThenInclude(c => c.TipoCarga)
                .FirstOrDefaultAsync(x => x.SolicitudFleteId == id);

            if (s is null) return null;

            return new SolicitudFleteDto
            {
                SolicitudFleteId = s.SolicitudFleteId,
                ClienteId = s.ClienteId,
                ClienteNombre = $"{s.Cliente.Nombre} {s.Cliente.Apellido}".Trim(),
                ConductorId = s.ConductorId,
                VehiculoId = s.VehiculoId,
                ConductorNombre = s.Conductor?.Usuario is { } u ? $"{u.Nombre} {u.Apellido}".Trim() : null,
                VehiculoDescripcion = s.Vehiculo != null ? $"{s.Vehiculo.Marca} {s.Vehiculo.Modelo}" : null,
                Patente = s.Vehiculo?.Patente,
                TipoServicio = s.TipoServicio,
                CanceladaPor = s.CanceladaPor,
                MotivoCancelacion = s.MotivoCancelacion,
                FechaSolicitud = s.FechaSolicitud,
                FechaProgramada = s.FechaProgramada,
                DireccionOrigen = s.DireccionOrigen,
                LatitudOrigen = s.LatitudOrigen,
                LongitudOrigen = s.LongitudOrigen,
                DireccionDestino = s.DireccionDestino,
                LatitudDestino = s.LatitudDestino,
                LongitudDestino = s.LongitudDestino,
                DistanciaKm = s.DistanciaKm,
                Precio = s.Precio,
                PrecioCliente = s.PrecioCliente,
                DescuentoPromocional = s.DescuentoPromocional,
                PromocionAplicada = s.PromocionAplicada,
                Estado = s.Estado,
                TipoVehiculo = s.TipoVehiculo,
                LlegadaOrigenUtc = s.LlegadaOrigenUtc,
                InicioViajeUtc = s.InicioViajeUtc,
                LlegadaDestinoUtc = s.LlegadaDestinoUtc,
                PinSeguridadValidado = s.PinSeguridadValidado,
                AhoraUtc = DateTime.UtcNow,
                MinutosEsperaCarga = _tarifas.MinutosEsperaCarga,
                MinutosEsperaDescarga = _tarifas.MinutosEsperaDescarga,
                Cargas = s.Cargas.Select(c => new CargaDto
                {
                    TipoCargaId = c.TipoCargaId,
                    TipoCargaNombre = c.TipoCarga.Nombre,
                    Cantidad = c.Cantidad,
                    PesoKg = c.PesoKg,
                    VolumenM3 = c.VolumenM3
                }).ToList()
            };
        }

        private bool EsUsuarioActual(int usuarioId) => SesionActual.EsUsuarioActual(HttpContext, usuarioId);

        private async Task<bool> EsConductorActualAsync(int? conductorId = null)
        {
            if (!SesionActual.TryObtenerUsuarioId(HttpContext, out var usuarioId)) return false;
            return await _context.Conductores.AsNoTracking().AnyAsync(c =>
                c.UsuarioId == usuarioId && (!conductorId.HasValue || c.ConductorId == conductorId.Value));
        }

        private async Task<bool> PuedeAccederSolicitudAsync(int solicitudId)
        {
            if (!SesionActual.TryObtenerUsuarioId(HttpContext, out var usuarioId)) return false;
            return await _context.SolicitudesFlete.AsNoTracking().AnyAsync(s =>
                s.SolicitudFleteId == solicitudId &&
                (s.ClienteId == usuarioId || (s.Conductor != null && s.Conductor.UsuarioId == usuarioId)));
        }

        private async Task<bool> PuedeCancelarAsync(SolicitudFlete solicitud, QuienCancela quien) =>
            quien == QuienCancela.Cliente
                ? EsUsuarioActual(solicitud.ClienteId)
                : await EsConductorActualAsync(solicitud.ConductorId);
    }
}
