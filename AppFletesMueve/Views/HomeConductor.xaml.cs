using AppFletesMueve.Models;
using AppFletesMueve.Services;
using Microsoft.Maui.Controls.Maps;
using Microsoft.Maui.Maps;
using Microsoft.Maui.ApplicationModel;
using Microsoft.AspNetCore.SignalR.Client;
using System.Collections.Generic;
using Microsoft.Maui.Graphics;

namespace AppFletesMueve.Views;

public partial class HomeConductor : ContentPage
{
    private readonly TransporteService _transporteService;
    private readonly IDirectionsService? _directionsService;
    private readonly IChatPageFactory _chatPageFactory;
    private HubConnection? _hub;
    private ToolbarItem? _chatToolbarItem;

    private int? _conductorId;
    private bool _enServicio;
    private bool _cambiandoServicio;
    private bool _chatAbierto;
    private bool _sincronizando;
    private bool _inicioVisible;
    private CancellationTokenSource? _syncCts;
    private IDispatcherTimer? _cronometro;
    private TimeSpan _desfaseServidor = TimeSpan.Zero;

    private VehiculoDisponibleDto? _vehiculoActivo;
    private List<VehiculoDisponibleDto> _misVehiculos = new();
    private Dictionary<Pin, SolicitudFleteDto> _pinToSolicitud = new();

    private SolicitudFleteDto? _solicitudPendiente;
    private SolicitudFleteDto? _solicitudEnCurso;
    private CancellationTokenSource? _ubicacionCts;

    public string Saludo { get; set; } = string.Empty;

    // Constructor compatible: permite inyección de servicios via DI o uso de instancias por defecto
    public HomeConductor(TransporteService? transporteService = null, IDirectionsService? directionsService = null, IChatPageFactory? chatPageFactory = null)
    {
        _transporteService = transporteService ?? new TransporteService();
        _directionsService = directionsService;
        _chatPageFactory = chatPageFactory ?? new ChatPageFactory();

        InitializeComponent();
        lblSaludo.Text = $"Hola, {SesionUsuario.Nombre}";

        // Botón de Chat en la barra
        _chatToolbarItem = new ToolbarItem { Text = "Chat", Order = ToolbarItemOrder.Primary };
        _chatToolbarItem.Clicked += ChatItem_Clicked;
        ToolbarItems.Add(_chatToolbarItem);

        SizeChanged += (_, _) => scrollPanel.MaximumHeightRequest = Math.Max(Height * 0.6, 200);
    }

    // ===================== CHAT =====================

    private async void ChatItem_Clicked(object? sender, EventArgs e)
    {
        var solicitudId = _solicitudEnCurso?.SolicitudFleteId ?? _solicitudPendiente?.SolicitudFleteId;
        if (solicitudId == null)
        {
            await MostrarDialogoAsync("Chat", "No hay solicitud activa o pendiente para chatear.", TipoDialogoMueve.Informacion);
            return;
        }

        if (_hub == null)
        {
            await MostrarDialogoAsync("Chat", "No hay conexión al servidor de mensajes.", TipoDialogoMueve.Error);
            return;
        }

        var group = $"solicitud-{solicitudId}";
        var user = Preferences.Get("Nombre", SesionUsuario.Nombre ?? "Conductor");

        var chatPage = _chatPageFactory.Create(_hub, group, user);

        // Mantener la conexión mientras el chat está abierto
        _chatAbierto = true;
        await Navigation.PushAsync(chatPage);
    }

    // ===================== MENÚ =====================

    private void AbrirMenu_Tapped(object? sender, TappedEventArgs e)
    {
        fondoMenu.IsVisible = true;
        panelMenu.IsVisible = true;
    }

    private void CerrarMenu_Tapped(object? sender, TappedEventArgs e)
    {
        fondoMenu.IsVisible = false;
        panelMenu.IsVisible = false;
    }

    private async void MiCuenta_Tapped(object? sender, TappedEventArgs e)
    {
        CerrarMenu_Tapped(sender, e);
        await Navigation.PushAsync(new CuentaPage());
    }

    private async void MisVehiculosMenu_Tapped(object? sender, TappedEventArgs e)
    {
        CerrarMenu_Tapped(sender, e);
        await Navigation.PushAsync(new MisVehiculosPage());
    }

    private async void Privacidad_Tapped(object? sender, TappedEventArgs e)
    {
        CerrarMenu_Tapped(sender, e);
        await Navigation.PushAsync(new LegalPage(privacidad: true));
    }

    private async void Terminos_Tapped(object? sender, TappedEventArgs e)
    {
        CerrarMenu_Tapped(sender, e);
        await Navigation.PushAsync(new LegalPage(privacidad: false));
    }

    // ===================== CICLO DE VIDA / SIGNALR =====================

    protected override async void OnAppearing()
    {
        base.OnAppearing();
        _chatAbierto = false;
        _inicioVisible = true;

        await CentrarEnUbicacionActualAsync();
        await CargarEstadoAsync();
        IniciarSincronizacion();
        IniciarCronometro();

        try
        {
            if (_hub == null)
            {
                _hub = new HubConnectionBuilder()
                    .WithUrl(TransporteService.HubUrl, ApiHttp.ConfigurarHub)
                    .WithAutomaticReconnect()
                    .Build();

                // Solo llegan solicitudes del tipo de vehículo con el que estoy en servicio
                _hub.On<SolicitudFleteDto>("NuevaSolicitud", solicitud =>
                {
                    MainThread.BeginInvokeOnMainThread(() => OnNuevaSolicitud(solicitud));
                });

                // Otro conductor la tomó o el cliente la canceló antes de aceptarla
                _hub.On<int>("SolicitudTomada", id =>
                {
                    MainThread.BeginInvokeOnMainThread(async () => await OnSolicitudTomadaAsync(id));
                });

                // El cliente canceló un viaje que ya había aceptado
                _hub.On<SolicitudFleteDto>("SolicitudCancelada", s =>
                {
                    MainThread.BeginInvokeOnMainThread(async () => await OnSolicitudCanceladaAsync(s));
                });

                // Cambio de etapa hecho desde otro dispositivo de la misma cuenta
                _hub.On<SolicitudFleteDto>("EtapaActualizada", _ =>
                {
                    MainThread.BeginInvokeOnMainThread(async () => await SincronizarAsync());
                });

                // Escuchar actualizaciones de conteo de mensajes no leídos via SignalR
                _hub.On<int>("UnreadCountUpdated", _ =>
                {
                    MainThread.BeginInvokeOnMainThread(async () => await ActualizarBadgeChatAsync());
                });

                // Volver a unirse a los grupos si la conexión se restablece
                _hub.Reconnected += async (string? connectionId) =>
                {
                    await UnirseGruposAsync();
                };

                // Evento local para pruebas sin servidor
                TransporteService.SolicitudCreada += OnSolicitudCreadaLocal;
            }

            // Si volvemos del chat la conexión ya está activa
            if (_hub.State == HubConnectionState.Disconnected)
                await _hub.StartAsync();

            // El chat sale del grupo de la solicitud al cerrarse: volver a unirse
            await UnirseGruposAsync();
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Error SignalR: {ex}");
        }
    }

    private async Task CentrarEnUbicacionActualAsync()
    {
        var permiso = await Permissions.CheckStatusAsync<Permissions.LocationWhenInUse>();
        if (permiso != PermissionStatus.Granted)
            permiso = await Permissions.RequestAsync<Permissions.LocationWhenInUse>();

        if (permiso != PermissionStatus.Granted)
            return;

        try
        {
            var solicitud = new GeolocationRequest(GeolocationAccuracy.Medium, TimeSpan.FromSeconds(10));
            var ubicacion = await Geolocation.Default.GetLocationAsync(solicitud);
            if (ubicacion != null)
            {
                mapConductor.MoveToRegion(MapSpan.FromCenterAndRadius(
                    new Location(ubicacion.Latitude, ubicacion.Longitude),
                    Distance.FromKilometers(5)));
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"No se pudo obtener ubicación del conductor: {ex}");
        }
    }

    private async Task ActualizarBadgeChatAsync()
    {
        var viaje = _solicitudEnCurso;
        if (viaje == null || !btnChatConductor.IsVisible)
            return;

        var usuario = Preferences.Get("Nombre", SesionUsuario.Nombre ?? "Conductor");
        var sinLeer = await _transporteService.ObtenerMensajesNoLeidosAsync(viaje.SolicitudFleteId, usuario);

        if (sinLeer > 0)
        {
            btnChatConductor.Text = $"Chat con el cliente ({sinLeer})";
            btnChatConductor.BackgroundColor = Color.FromArgb("#C62828");
            btnChatConductor.TextColor = Colors.White;
            btnChatConductor.BorderColor = Color.FromArgb("#C62828");
        }
        else
        {
            btnChatConductor.Text = "Chat con el cliente";
            btnChatConductor.BackgroundColor = Colors.White;
            btnChatConductor.TextColor = Color.FromArgb("#E65100");
            btnChatConductor.BorderColor = Color.FromArgb("#E65100");
        }
    }
    protected override async void OnDisappearing()
    {
        base.OnDisappearing();
        _inicioVisible = false;

        // Con el servicio iniciado, un viaje en curso o el chat abierto, la conexión
        // sigue activa aunque el conductor mire otra pestaña
        if (_chatAbierto || _enServicio || _solicitudEnCurso != null)
            return;

        DetenerSincronizacion();
        DetenerCronometro();

        try
        {
            if (_hub != null)
            {
                await _hub.StopAsync();
                await _hub.DisposeAsync();
                _hub = null;
            }
            TransporteService.SolicitudCreada -= OnSolicitudCreadaLocal;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Error stopping hub: {ex}");
        }
    }

    private static string GrupoServicio(VehiculoDisponibleDto vehiculo) => $"drivers-{vehiculo.TipoVehiculo}";

    private async Task UnirseGruposAsync()
    {
        if (_hub == null || _hub.State != HubConnectionState.Connected)
            return;

        try
        {
            if (_enServicio && _vehiculoActivo != null)
                await _hub.SendAsync("JoinGroup", GrupoServicio(_vehiculoActivo));

            if (_solicitudEnCurso != null)
                await _hub.SendAsync("JoinGroup", $"solicitud-{_solicitudEnCurso.SolicitudFleteId}");
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Error uniéndose a los grupos: {ex}");
        }
    }

    private async Task SalirDeGrupoServicioAsync()
    {
        if (_hub == null || _hub.State != HubConnectionState.Connected || _vehiculoActivo == null)
            return;

        try
        {
            await _hub.SendAsync("LeaveGroup", GrupoServicio(_vehiculoActivo));
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Error saliendo del grupo de servicio: {ex}");
        }
    }

    private void OnNuevaSolicitud(SolicitudFleteDto solicitud)
    {
        try
        {
            if (!_enServicio || _solicitudEnCurso != null)
                return;

            // Si no hay otra solicitud en pantalla, mostrar esta
            if (_solicitudPendiente == null)
            {
                _solicitudPendiente = solicitud;
                MostrarViajePendiente(solicitud);
                _ = AvisarNuevaSolicitudAsync();
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine(ex);
        }
    }
    private void IrAInicio()
    {
        if (Parent is NavigationPage navegacion && navegacion.Parent is TabbedPage pestanas)
            pestanas.CurrentPage = navegacion;
    }

    private async Task AvisarNuevaSolicitudAsync()
    {
        if (_inicioVisible)
            return;

        var pagina = Application.Current?.Windows.FirstOrDefault()?.Page;
        if (pagina == null)
            return;

        bool ver = await MueveDialog.ConfirmarAsync(
            pagina,
            "Nuevo viaje disponible",
            "Hay un nuevo viaje disponible.",
            "Ver viaje",
            "Después",
            TipoDialogoMueve.Informacion);
        if (ver)
            IrAInicio();
    }
    private async Task OnSolicitudTomadaAsync(int solicitudId)
    {
        // Otro conductor la tomó o el cliente la canceló: sacarla de la pantalla
        if (_solicitudEnCurso != null || _solicitudPendiente?.SolicitudFleteId != solicitudId)
            return;

        _solicitudPendiente = null;
        await CargarEstadoAsync(); // muestra la siguiente pendiente o "buscando viajes"
    }

    private async Task OnSolicitudCanceladaAsync(SolicitudFleteDto s)
    {
        if (_solicitudEnCurso?.SolicitudFleteId != s.SolicitudFleteId)
            return;
        if (s.CanceladaPor == "Conductor") return;
        StopUbicacionUpdates();
        _solicitudEnCurso = null;
        await MostrarDialogoAsync("Viaje cancelado", TextoCancelacion(s), TipoDialogoMueve.Advertencia);
        await CargarEstadoAsync();
    }

    private void OnSolicitudCreadaLocal(SolicitudFleteDto solicitud)
    {
        MainThread.BeginInvokeOnMainThread(() =>
        {
            try
            {
                RenderSolicitudOnMap(solicitud);

                var refPin = new Pin
                {
                    Label = $"${solicitud.Precio:N0} - {solicitud.ClienteNombre}",
                    Location = new Location(solicitud.LatitudOrigen, solicitud.LongitudOrigen)
                };
                _pinToSolicitud[refPin] = solicitud;
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine(ex);
            }
        });
    }

    // ===================== RESPALDO: CONSULTA PERIÓDICA =====================

    private void IniciarSincronizacion()
    {
        DetenerSincronizacion();
        _syncCts = new CancellationTokenSource();
        var token = _syncCts.Token;

        _ = Task.Run(async () =>
        {
            while (!token.IsCancellationRequested)
            {
                try
                {
                    await Task.Delay(10000, token);
                }
                catch (TaskCanceledException)
                {
                    break;
                }

                MainThread.BeginInvokeOnMainThread(async () =>
                {
                    try { await SincronizarAsync(); }
                    catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"Error sincronizando: {ex}"); }
                });
            }
        }, token);
    }

    private void DetenerSincronizacion()
    {
        try
        {
            _syncCts?.Cancel();
            _syncCts = null;
        }
        catch { }
    }

    private async Task SincronizarAsync()
    {
        if (_sincronizando || _cambiandoServicio || _conductorId == null)
            return;

        _sincronizando = true;
        try
        {
            // Si la conexión en tiempo real se cayó, volver a abrirla y a unirse a los grupos
            if (_hub != null && _hub.State == HubConnectionState.Disconnected)
            {
                try
                {
                    await _hub.StartAsync();
                    await UnirseGruposAsync();
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"No se pudo reconectar el hub: {ex}");
                }
            }
            // Con un viaje en curso: ¿lo cancelaron, terminó o cambió de etapa?
            if (_solicitudEnCurso != null)
            {
                var actual = await _transporteService.ObtenerSolicitudAsync(_solicitudEnCurso.SolicitudFleteId);
                if (actual == null)
                    return; // sin conexión

                if (actual.Estado == "Cancelada" || actual.Estado == "Completada")
                {
                    StopUbicacionUpdates();
                    _solicitudEnCurso = null;

                    await MostrarDialogoAsync(
                        actual.Estado == "Cancelada" ? "Viaje cancelado" : "Viaje finalizado",
                        actual.Estado == "Cancelada" ? TextoCancelacion(actual) : "El viaje ya fue finalizado.",
                        actual.Estado == "Cancelada" ? TipoDialogoMueve.Advertencia : TipoDialogoMueve.Exito);

                    await CargarEstadoAsync();
                    return;
                }

                if (actual.Estado != _solicitudEnCurso.Estado)
                {
                    AsignarViajeEnCurso(actual);
                    MostrarViajeEnCurso(actual);
                }
                await ActualizarBadgeChatAsync();
                return;
            }

            // En servicio y sin viaje: mantener al día la solicitud que se muestra
            var vehiculo = _vehiculoActivo;
            if (!_enServicio || vehiculo == null)
                return;

            var pendientes = await _transporteService.ObtenerSolicitudesPendientes(vehiculo.TipoVehiculo);
            var primera = pendientes.FirstOrDefault();

            if (primera?.SolicitudFleteId == _solicitudPendiente?.SolicitudFleteId)
                return;

            _solicitudPendiente = primera;
            if (primera != null)
                MostrarViajePendiente(primera);
            else
                MostrarSinViajes("Buscando viajes disponibles...");
        }
        finally
        {
            _sincronizando = false;
        }
    }

    // ===================== CONTADOR DE ESPERA =====================

    private void IniciarCronometro()
    {
        DetenerCronometro();
        _cronometro = Dispatcher.CreateTimer();
        _cronometro.Interval = TimeSpan.FromSeconds(1);
        _cronometro.Tick += (_, _) => ActualizarContador();
        _cronometro.Start();
    }

    private void DetenerCronometro()
    {
        if (_cronometro == null)
            return;

        _cronometro.Stop();
        _cronometro = null;
    }

    private void AsignarViajeEnCurso(SolicitudFleteDto s)
    {
        _solicitudEnCurso = s;

        // Diferencia entre el reloj del servidor y el del teléfono
        _desfaseServidor = s.AhoraUtc == default ? TimeSpan.Zero : s.AhoraUtc - DateTime.UtcNow;
    }

    private static string FormatoTiempo(TimeSpan t) => $"{(int)t.TotalMinutes:00}:{t.Seconds:00}";

    private void ActualizarContador()
    {
        var s = _solicitudEnCurso;

        DateTime? desde = s?.Estado switch
        {
            "EnOrigen" => s.LlegadaOrigenUtc,
            "EnDestino" => s.LlegadaDestinoUtc,
            _ => null
        };

        if (s == null || desde == null)
        {
            lblContador.IsVisible = false;
            barraContador.IsVisible = false;
            return;
        }

        var incluidos = TimeSpan.FromMinutes(s.Estado == "EnOrigen" ? s.MinutosEsperaCarga : s.MinutosEsperaDescarga);
        var etiqueta = s.Estado == "EnOrigen" ? "Tiempo de carga" : "Tiempo de descarga";

        var transcurrido = DateTime.UtcNow + _desfaseServidor - desde.Value;
        if (transcurrido < TimeSpan.Zero)
            transcurrido = TimeSpan.Zero;

        lblContador.IsVisible = true;
        barraContador.IsVisible = true;

        if (transcurrido <= incluidos)
        {
            var progreso = incluidos.TotalSeconds > 0 ? transcurrido.TotalSeconds / incluidos.TotalSeconds : 1;
            var color = progreso >= 0.8 ? Color.FromArgb("#E65100") : Color.FromArgb("#2E7D32");

            lblContador.Text = $"{etiqueta}: {FormatoTiempo(transcurrido)} de {FormatoTiempo(incluidos)}";
            lblContador.TextColor = color;
            barraContador.Progress = progreso;
            barraContador.ProgressColor = color;
        }
        else
        {
            var extra = transcurrido - incluidos;
            var rojo = Color.FromArgb("#C62828");

            lblContador.Text = $"{etiqueta} extra: +{FormatoTiempo(extra)} ({(int)Math.Ceiling(extra.TotalMinutes)} min)";
            lblContador.TextColor = rojo;
            barraContador.Progress = 1;
            barraContador.ProgressColor = rojo;
        }
    }

    // ===================== ESTADO =====================

    private async Task CargarEstadoAsync()
    {
        if (_conductorId is null)
        {
            var conductor = await _transporteService.ObtenerConductorPorUsuario(SesionUsuario.UsuarioId);
            if (conductor is null)
            {
                MostrarSinViajes("Todavía no tenés un perfil de conductor cargado.");
                btnCompletarPerfil.IsVisible = true;
                ActualizarUiServicio();
                return;
            }

            _conductorId = conductor.ConductorId;
            _enServicio = conductor.Disponible;
        }

        _misVehiculos = await _transporteService.ObtenerVehiculosDeConductor(_conductorId.Value);

        // Prioridad 1: ¿ya tengo un viaje en curso?
        var activo = await _transporteService.ObtenerViajeActivoDeConductor(_conductorId.Value);
        if (activo != null)
        {
            AsignarViajeEnCurso(activo);
            _vehiculoActivo = _misVehiculos.FirstOrDefault(v => v.VehiculoId == activo.VehiculoId);
            ActualizarUiServicio();
            MostrarViajeEnCurso(activo);
            return;
        }

        _solicitudEnCurso = null;

        // El vehículo en servicio es el único marcado como disponible
        var vehiculo = _enServicio ? _misVehiculos.FirstOrDefault(v => v.Disponible) : null;
        _vehiculoActivo = vehiculo;
        if (vehiculo == null)
            _enServicio = false;

        ActualizarUiServicio();

        if (!_enServicio || vehiculo == null)
        {
            _solicitudPendiente = null;
            MostrarSinViajes("Estás fuera de servicio. Tocá INICIAR para recibir viajes.");
            return;
        }

        // Prioridad 2: ¿hay algún viaje pendiente de mi tipo de vehículo?
        var pendientes = await _transporteService.ObtenerSolicitudesPendientes(vehiculo.TipoVehiculo);
        _solicitudPendiente = pendientes.FirstOrDefault();

        if (_solicitudPendiente != null)
            MostrarViajePendiente(_solicitudPendiente);
        else
            MostrarSinViajes("Buscando viajes disponibles...");
    }

    private void ActualizarUiServicio()
    {
        if (_enServicio && _vehiculoActivo != null)
        {
            lblEstadoServicio.Text = $"En servicio · {_vehiculoActivo.Marca} {_vehiculoActivo.Modelo} ({_vehiculoActivo.Patente})";
            lblEstadoServicio.TextColor = Color.FromArgb("#2E7D32");
            btnServicio.Text = "EN SERVICIO  ▾";
            btnServicio.BackgroundColor = Color.FromArgb("#1565C0");
        }
        else
        {
            lblEstadoServicio.Text = "Fuera de servicio";
            lblEstadoServicio.TextColor = Color.FromArgb("#757575");
            btnServicio.Text = "INICIAR SERVICIO";
            btnServicio.BackgroundColor = Color.FromArgb("#2E7D32");
        }

        btnServicio.IsVisible = _conductorId != null;
        btnMisVehiculos.IsVisible = _conductorId != null;
    }

    private void MostrarSinViajes(string mensaje)
    {
        contenedorViaje.IsVisible = false;
        lblSinViajes.IsVisible = true;
        lblSinViajes.Text = mensaje;
    }

    private string TextoVehiculoActivo()
    {
        return _vehiculoActivo != null
            ? $"Vehículo: {_vehiculoActivo.Marca} {_vehiculoActivo.Modelo} ({_vehiculoActivo.Patente})"
            : "Vehículo: el tuyo";
    }

    private void MostrarViajePendiente(SolicitudFleteDto s)
    {
        btnCompletarPerfil.IsVisible = false;
        btnCancelarViaje.IsVisible = false;
        lblSinViajes.IsVisible = false;
        contenedorViaje.IsVisible = true;

        lblTituloViaje.Text = "Solicitud de Viaje";
        lblCliente.Text = $"Cliente: {s.ClienteNombre}";
        lblOrigen.Text = $"Origen: {s.DireccionOrigen}";
        lblDestino.Text = $"Destino: {s.DireccionDestino}";
        lblVehiculo.Text = TextoVehiculoActivo();
        lblPrecio.Text = $"$ {s.Precio:N0}";

        lblContador.IsVisible = false;
        btnChatConductor.IsVisible = false;
        btnNavegar.IsVisible = false;
        btnAccion.Text = "ACEPTAR VIAJE";

        try
        {
            RenderSolicitudOnMap(s);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Error renderizando solicitud en mapa: {ex}");
        }
    }

    private void MostrarViajeEnCurso(SolicitudFleteDto s)
    {
        btnCompletarPerfil.IsVisible = false;
        btnCancelarViaje.IsVisible = true;
        lblSinViajes.IsVisible = false;
        contenedorViaje.IsVisible = true;

        var vehiculo = _misVehiculos.FirstOrDefault(v => v.VehiculoId == s.VehiculoId);

        lblCliente.Text = $"Cliente: {s.ClienteNombre}";
        lblOrigen.Text = $"Origen: {s.DireccionOrigen}";
        lblDestino.Text = $"Destino: {s.DireccionDestino}";
        lblVehiculo.Text = vehiculo != null
            ? $"Vehículo: {vehiculo.Marca} {vehiculo.Modelo} ({vehiculo.Patente})"
            : "Vehículo asignado";
        lblPrecio.Text = $"$ {s.Precio:N0}";

        // Cada etapa tiene su título y su botón de avance
        switch (s.Estado)
        {
            case "Aceptada":
                lblTituloViaje.Text = "Dirigite al origen";
                btnNavegar.Text = "NAVEGAR AL ORIGEN";
                btnNavegar.IsVisible = true;
                btnAccion.Text = "LLEGUÉ AL ORIGEN";
                break;
            case "EnOrigen":
                lblTituloViaje.Text = "Carga en el origen";
                btnNavegar.IsVisible = false;
                btnAccion.Text = "INICIAR VIAJE";
                break;
            case "EnCurso":
                lblTituloViaje.Text = "Viaje en curso";
                btnNavegar.Text = "NAVEGAR AL DESTINO";
                btnNavegar.IsVisible = true;
                btnAccion.Text = "LLEGUÉ AL DESTINO";
                break;
            case "EnDestino":
                lblTituloViaje.Text = "Descarga en el destino";
                btnNavegar.IsVisible = false;
                btnAccion.Text = "FINALIZAR VIAJE";
                break;
            default:
                lblTituloViaje.Text = "Viaje";
                btnNavegar.IsVisible = false;
                btnAccion.Text = "ACTUALIZAR";
                break;
        }

        btnChatConductor.IsVisible = true;
        ActualizarContador();

        try
        {
            RenderSolicitudOnMap(s);

            // El envío de ubicación no se reinicia en cada cambio de etapa
            if (_ubicacionCts == null)
                StartUbicacionUpdates(s.SolicitudFleteId);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Error iniciando viaje en curso: {ex}");
        }
        _ = ActualizarBadgeChatAsync();
    }

    // ===================== INICIAR / DETENER SERVICIO =====================

    private async void Servicio_Clicked(object? sender, EventArgs e)
    {
        if (_conductorId is not { } conductorId || _cambiandoServicio)
            return;

        _cambiandoServicio = true;
        btnServicio.IsEnabled = false;
        try
        {
            if (_enServicio)
            {
                var accion = await MueveDialog.SeleccionarAsync(
                    this,
                    "Servicio activo",
                    new[] { "Detener servicio" },
                    "Cancelar",
                    "Elegí qué querés hacer con tu disponibilidad.",
                    TipoDialogoMueve.Informacion);
                if (accion != "Detener servicio")
                    return;

                var confirmar = await MueveDialog.ConfirmarAsync(
                    this,
                    "Detener servicio",
                    "Dejarás de recibir solicitudes nuevas. ¿Querés continuar?",
                    "Sí, detener",
                    "Cancelar",
                    TipoDialogoMueve.Advertencia);
                if (confirmar)
                    await DetenerServicioAsync(conductorId);
            }
            else
                await IniciarServicioAsync(conductorId);
        }
        finally
        {
            btnServicio.IsEnabled = true;
            _cambiandoServicio = false;
        }
    }

    private async Task IniciarServicioAsync(int conductorId)
    {
        if (_misVehiculos.Count == 0)
            _misVehiculos = await _transporteService.ObtenerVehiculosDeConductor(conductorId);

        if (_misVehiculos.Count == 0)
        {
            await MostrarDialogoAsync("No tenés vehículos", "Todavía no tenés vehículos cargados. Agregá uno en Mis vehículos para poder trabajar.", TipoDialogoMueve.Advertencia);
            return;
        }

        var elegido = await ElegirVehiculoAsync();
        if (elegido == null)
            return;

        double? lat = null;
        double? lon = null;
        try
        {
            var loc = await Geolocation.Default.GetLastKnownLocationAsync();
            if (loc != null)
            {
                lat = loc.Latitude;
                lon = loc.Longitude;
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"No se pudo obtener la ubicación: {ex}");
        }

        var (ok, mensaje) = await _transporteService.ActivarConductorAsync(conductorId, elegido.VehiculoId, lat, lon);
        if (!ok)
        {
            await MostrarDialogoAsync("No se pudo iniciar", mensaje ?? "No se pudo iniciar el servicio.", TipoDialogoMueve.Error);
            return;
        }

        _enServicio = true;
        _vehiculoActivo = elegido;
        ActualizarUiServicio();
        await UnirseGruposAsync();
        await CargarEstadoAsync();
    }

    private async Task DetenerServicioAsync(int conductorId)
    {
        if (_solicitudEnCurso != null)
        {
            await MostrarDialogoAsync("Viaje en curso", "Tenés un viaje en curso. Finalizalo antes de detener las solicitudes.", TipoDialogoMueve.Advertencia);
            return;
        }

        var (ok, mensaje) = await _transporteService.DesactivarConductorAsync(conductorId);
        if (!ok)
        {
            await MostrarDialogoAsync("No se pudo detener", mensaje ?? "No se pudo detener el servicio.", TipoDialogoMueve.Error);
            return;
        }

        await SalirDeGrupoServicioAsync();

        _enServicio = false;
        _vehiculoActivo = null;
        _solicitudPendiente = null;
        mapConductor.Pins.Clear();
        mapConductor.MapElements.Clear();

        ActualizarUiServicio();
        MostrarSinViajes("Estás fuera de servicio. Tocá INICIAR para recibir viajes.");
    }

    private async Task<VehiculoDisponibleDto?> ElegirVehiculoAsync()
    {
        if (_misVehiculos.Count == 1)
            return _misVehiculos[0];

        var opciones = _misVehiculos
            .Select(v => $"{v.Marca} {v.Modelo} · {v.Patente} ({NombreTipo(v.TipoVehiculo)})")
            .ToArray();

        var elegida = await MueveDialog.SeleccionarAsync(
            this,
            "¿Con qué vehículo vas a trabajar?",
            opciones,
            "Cancelar",
            "Elegí el vehículo que estará disponible para recibir viajes.",
            TipoDialogoMueve.Informacion);
        if (string.IsNullOrEmpty(elegida))
            return null;

        var indice = Array.IndexOf(opciones, elegida);
        return indice >= 0 ? _misVehiculos[indice] : null;
    }

    private static string NombreTipo(string tipo) => tipo switch
    {
        "CamionChico" => "Camión chico",
        "CamionMediano" => "Camión mediano",
        "CamionGrande" => "Camión grande",
        "Furgon" => "Furgón",
        _ => tipo
    };

    // ===================== MAPA =====================

    private async void RenderSolicitudOnMap(SolicitudFleteDto s)
    {
        if (s == null) return;

        mapConductor.Pins.Clear();
        mapConductor.MapElements.Clear();

        var origen = new Location(s.LatitudOrigen, s.LongitudOrigen);
        var destino = new Location(s.LatitudDestino, s.LongitudDestino);

        mapConductor.Pins.Add(new Pin { Label = $"Origen: {s.DireccionOrigen}", Location = origen });
        mapConductor.Pins.Add(new Pin { Label = $"Destino: {s.DireccionDestino}", Location = destino });

        var poly = new Polyline
        {
            StrokeColor = Color.FromArgb("#E65100"),
            StrokeWidth = 6
        };

        // Intentar obtener ruta real, con fallback a línea directa
        try
        {
            var puntos = _directionsService != null
                ? await _directionsService.GetRoutePointsAsync(origen.Latitude, origen.Longitude, destino.Latitude, destino.Longitude)
                : null;

            if (puntos != null && puntos.Count > 0)
            {
                foreach (var p in puntos)
                    poly.Geopath.Add(p);
            }
            // Si no hay ruta disponible, dejamos visibles los dos puntos sin dibujar
            // una diagonal que podría confundirse con una ruta real.
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Error obteniendo ruta conductor: {ex}");
            poly.Geopath.Clear();
        }

        if (poly.Geopath.Count > 1)
            mapConductor.MapElements.Add(poly);

        var distanciaKm = TransporteService.HaversineDistanceKm(s.LatitudOrigen, s.LongitudOrigen, s.LatitudDestino, s.LongitudDestino);
        var radioKm = Math.Max(1, distanciaKm / 2.0);
        mapConductor.MoveToRegion(MapSpan.FromCenterAndRadius(origen, Distance.FromKilometers(radioKm)));
    }

    private void StartUbicacionUpdates(int solicitudId)
    {
        _ubicacionCts?.Cancel();
        _ubicacionCts = new CancellationTokenSource();
        var token = _ubicacionCts.Token;

        _ = Task.Run(async () =>
        {
            while (!token.IsCancellationRequested)
            {
                try
                {
                    var loc = await Geolocation.Default.GetLocationAsync();
                    if (loc != null && _hub != null && _hub.State == HubConnectionState.Connected)
                    {
                        await _hub.SendAsync("ActualizarUbicacion", solicitudId, loc.Latitude, loc.Longitude);
                    }
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"Error enviando ubicación: {ex}");
                }

                try
                {
                    await Task.Delay(3000, token);
                }
                catch (TaskCanceledException)
                {
                    break;
                }
            }
        }, token);
    }

    private void StopUbicacionUpdates()
    {
        try
        {
            _ubicacionCts?.Cancel();
            _ubicacionCts = null;
        }
        catch { }
    }
    private const double AlturaCabeceraPanel = 64;
    private bool _panelColapsado;

    private async Task ColapsarPanelAsync()
    {
        if (_panelColapsado)
            return;

        _panelColapsado = true;
        var desplazamiento = Math.Max(panelPrincipal.Height - AlturaCabeceraPanel, 0);
        await panelPrincipal.TranslateToAsync(0, desplazamiento, 250, Easing.CubicOut);
    }

    private async Task ExpandirPanelAsync()
    {
        if (!_panelColapsado)
            return;

        _panelColapsado = false;
        await panelPrincipal.TranslateToAsync(0, 0, 250, Easing.CubicOut);
    }

    private async void PanelCabecera_Swiped(object? sender, SwipedEventArgs e)
    {
        if (e.Direction == SwipeDirection.Down)
            await ColapsarPanelAsync();
        else if (e.Direction == SwipeDirection.Up)
            await ExpandirPanelAsync();
    }

    private async void PanelCabecera_Tapped(object? sender, TappedEventArgs e)
    {
        if (_panelColapsado)
            await ExpandirPanelAsync();
        else
            await ColapsarPanelAsync();
    }
    // ===================== ACCIONES =====================

    private async void MisVehiculos_Clicked(object? sender, EventArgs e)
    {
        await Navigation.PushAsync(new MisVehiculosPage());
    }

    private async void CompletarPerfil_Clicked(object? sender, EventArgs e)
    {
        await Navigation.PushAsync(new CompletarPerfilConductorPage());
    }

    private async void Navegar_Clicked(object? sender, EventArgs e)
    {
        var viaje = _solicitudEnCurso;
        if (viaje == null)
            return;

        var (latitud, longitud) = viaje.Estado == "Aceptada"
            ? (viaje.LatitudOrigen, viaje.LongitudOrigen)
            : (viaje.LatitudDestino, viaje.LongitudDestino);

        var destino = FormattableString.Invariant($"{latitud},{longitud}");
        var url = $"https://www.google.com/maps/dir/?api=1&destination={destino}&travelmode=driving";

        if (!await Launcher.Default.OpenAsync(new Uri(url)))
            await MostrarDialogoAsync("No se pudo abrir Maps", "Instalá o actualizá Google Maps para iniciar la navegación.", TipoDialogoMueve.Advertencia);
    }

    // Botón principal: acepta un viaje pendiente o avanza a la siguiente etapa del viaje en curso
    private async void AceptarViaje_Clicked(object? sender, EventArgs e)
    {
        btnAccion.IsEnabled = false;
        try
        {
            if (_solicitudEnCurso != null)
            {
                await AvanzarViajeAsync(_solicitudEnCurso);
                return;
            }

            if (_solicitudPendiente != null && _conductorId.HasValue && _vehiculoActivo != null)
            {
                var solicitudId = _solicitudPendiente.SolicitudFleteId;

                var ok = await _transporteService.AceptarSolicitudAsync(
                    solicitudId, _conductorId.Value, _vehiculoActivo.VehiculoId);

                await MostrarDialogoAsync(
                    ok ? "Viaje aceptado" : "No se pudo aceptar",
                    ok ? "Viaje aceptado. Dirigite al origen." : "No se pudo aceptar. Puede que otro conductor ya lo haya tomado.",
                    ok ? TipoDialogoMueve.Exito : TipoDialogoMueve.Error);

                if (ok && _hub != null && _hub.State == HubConnectionState.Connected)
                {
                    try
                    {
                        await _hub.SendAsync("JoinGroup", $"solicitud-{solicitudId}");
                    }
                    catch (Exception ex)
                    {
                        System.Diagnostics.Debug.WriteLine($"No se pudo unir al grupo de la solicitud al aceptar: {ex}");
                    }
                }

                _solicitudPendiente = null;
                await CargarEstadoAsync();
            }
        }
        catch (Exception ex)
        {
            await MostrarDialogoAsync("Sin conexión", "No se pudo conectar con el servidor.", TipoDialogoMueve.Error);
            System.Diagnostics.Debug.WriteLine($"Error en acción de viaje: {ex}");
        }
        finally
        {
            btnAccion.IsEnabled = true;
        }
    }

    private async Task AvanzarViajeAsync(SolicitudFleteDto viaje)
    {
        SolicitudFleteDto? actualizado;
        string? mensajeError = null;

        switch (viaje.Estado)
        {
            case "Aceptada":
                var pinSeguridad = await MueveDialog.PedirTextoAsync(
                    this,
                    "Confirmar llegada",
                    "Pedile al cliente el PIN de seguridad de 3 dígitos.",
                    "Confirmar",
                    "Cancelar",
                    placeholder: "000",
                    maxLength: 3,
                    teclado: Keyboard.Numeric,
                    tipo: TipoDialogoMueve.Informacion);
                if (pinSeguridad == null)
                    return;

                var llegada = await _transporteService.LlegueAlOrigenAsync(viaje.SolicitudFleteId, pinSeguridad);
                actualizado = llegada.Solicitud;
                mensajeError = llegada.Mensaje;
                break;

            case "EnOrigen":
                actualizado = await _transporteService.IniciarViajeAsync(viaje.SolicitudFleteId);
                break;

            case "EnCurso":
                actualizado = await _transporteService.LlegueAlDestinoAsync(viaje.SolicitudFleteId);
                break;

            case "EnDestino":
                {
                    StopUbicacionUpdates();
                    var completado = await _transporteService.CompletarSolicitud(viaje.SolicitudFleteId);

                    await MostrarDialogoAsync(
                        completado != null ? "Viaje finalizado" : "No se pudo finalizar",
                        completado != null ? "Viaje finalizado correctamente." : "No se pudo finalizar el viaje.",
                        completado != null ? TipoDialogoMueve.Exito : TipoDialogoMueve.Error);

                    _solicitudEnCurso = null;
                    await CargarEstadoAsync();
                    return;
                }

            default:
                return;
        }

        if (actualizado == null)
        {
            // El servidor rechazó el paso (por ejemplo, el cliente canceló): refrescar la pantalla
            await SincronizarAsync();

            if (_solicitudEnCurso?.SolicitudFleteId == viaje.SolicitudFleteId && _solicitudEnCurso.Estado == viaje.Estado)
                await MostrarDialogoAsync("No se pudo actualizar", mensajeError ?? "No se pudo actualizar el viaje. Revisá tu conexión.", TipoDialogoMueve.Error);

            return;
        }        

        AsignarViajeEnCurso(actualizado);
        MostrarViajeEnCurso(actualizado);
    }
    private async void CancelarViaje_Clicked(object? sender, EventArgs e)
    {
        var viaje = _solicitudEnCurso;
        if (viaje == null)
            return;

        var motivo = await MueveDialog.SeleccionarAsync(
            this,
            "¿Por qué cancelás el viaje?",
            MotivosCancelacion.Conductor,
            "Volver",
            "Elegí un motivo para informar al cliente.");
        if (string.IsNullOrEmpty(motivo))
            return;

        bool confirmar = await MueveDialog.ConfirmarAsync(
            this,
            "Cancelar viaje",
            $"¿Querés cancelar el viaje?\nMotivo: {motivo}",
            "Sí, cancelar",
            "Volver",
            TipoDialogoMueve.Advertencia);
        if (!confirmar)
            return;

        var (ok, mensaje) = await _transporteService.CancelarViajeAsync(viaje.SolicitudFleteId, "Conductor", motivo);
        if (!ok)
        {
            await MostrarDialogoAsync("No se pudo cancelar", mensaje ?? "No se pudo cancelar. Probá de nuevo.", TipoDialogoMueve.Error);
            return;
        }

        StopUbicacionUpdates();
        _solicitudEnCurso = null;
        await CargarEstadoAsync();
    }

    private static string TextoCancelacion(SolicitudFleteDto s)
    {
        if (s.CanceladaPor == "Conductor")
            return "El viaje fue cancelado desde tu cuenta.";

        var motivo = string.IsNullOrWhiteSpace(s.MotivoCancelacion) ? string.Empty : $" Motivo: {s.MotivoCancelacion}";
        return $"El cliente canceló el viaje.{motivo}";
    }
    private async void CerrarSesion_Tapped(object? sender, TappedEventArgs e)
    {
        if (_solicitudEnCurso != null)
        {
            await MostrarDialogoAsync("Viaje en curso", "Tenés un viaje en curso. Finalizalo antes de cerrar sesión.", TipoDialogoMueve.Advertencia);
            return;
        }

        if (_enServicio)
        {
            await MostrarDialogoAsync("Servicio activo", "Primero detené el servicio para poder cerrar sesión.", TipoDialogoMueve.Advertencia);
            return;
        }

        bool salir = await MueveDialog.ConfirmarAsync(
            this,
            "Cerrar sesión",
            "¿Deseás cerrar sesión?",
            "Sí, cerrar",
            "Cancelar",
            TipoDialogoMueve.Advertencia);
        if (!salir) return;

        await SesionService.CerrarAsync(
            "Cerraste sesión correctamente.",
            avisarAlServidor: true,
            tipoMensaje: TipoDialogoMueve.Exito);
    }

    private Task MostrarDialogoAsync(string titulo, string mensaje, TipoDialogoMueve tipo) =>
        MueveDialog.MostrarAsync(this, titulo, mensaje, tipo);

    private void OnMapPinClicked(object? sender, EventArgs e)
    {
        // Método vacío: el evento PinClicked no existe en MAUI Maps.
    }
}
