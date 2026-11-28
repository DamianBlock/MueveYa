using AppFletesMueve.Services;
using AppFletesMueve.ViewModels;
using AppFletesMueve.Models;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Maui.Controls.Maps;
using Microsoft.Maui.Maps;
using Microsoft.Maui.Devices.Sensors;
using Microsoft.Maui.ApplicationModel;
using Microsoft.Maui.Storage;
using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Maui.Graphics;

namespace AppFletesMueve.Views
{
    public partial class HomeCliente : ContentPage
    {
        private ToolbarItem? _chatToolbarItem;

        private readonly IDirectionsService _directionsService;
        private readonly TransporteService _transporteService;
        private readonly PlacesService _placesService;
        private Location? _ultimoDestino;
        private Location? _ultimoOrigen;
        private List<ItemCargaRequest> _cargaSeleccionada = new();
        private CancellationTokenSource? _debounceCtsOrigen;
        private CancellationTokenSource? _debounceCtsDestino;
        private bool _eligiendoOrigenEnMapa;
        private bool _eligiendoDestinoEnMapa;
        private string? _origenDescripcionSeleccionada;
        private string? _destinoDescripcionSeleccionada;
        private HubConnection? _hubCliente;
        private readonly IChatPageFactory _chatPageFactory;
        private int? _solicitudActivaId;
        // private Pin? _pinConductor;
        private readonly CotizacionViewModel _cotizacionVm = new();
        private bool _viajeActivoVerificado;
        private int _trayectoVersion;

        public HomeCliente(IDirectionsService directionsService, TransporteService transporteService, PlacesService placesService, IChatPageFactory chatPageFactory)
        {
            _directionsService = directionsService ?? throw new ArgumentNullException(nameof(directionsService));
            _transporteService = transporteService ?? throw new ArgumentNullException(nameof(transporteService));
            _placesService = placesService ?? throw new ArgumentNullException(nameof(placesService));
            _chatPageFactory = chatPageFactory ?? throw new ArgumentNullException(nameof(chatPageFactory));

            InitializeComponent();
            SizeChanged += (_, _) => scrollPanel.MaximumHeightRequest = Math.Max(Height * 0.55, 200);
            sheetCotizacion.BindingContext = _cotizacionVm;
            Loaded += async (_, _) => await VerificarViajeActivoAsync();
            mapCliente.MapClicked += async (_, _) => await OcultarTecladoAsync();

            string nombre = Preferences.Get("Nombre", "Cliente");
            lblBienvenida.Text = $"Hola, {nombre}";

            // Añadir botón de Chat en la barra de la página
            _chatToolbarItem = new ToolbarItem
            {
                Text = "Chat",
                Order = ToolbarItemOrder.Primary
            };
            _chatToolbarItem.Clicked += ChatItem_Clicked;
            ToolbarItems.Add(_chatToolbarItem);
        }

        // Inicializa la conexión SignalR y registra handlers de forma centralizada
        private async Task InitializeHubAsync()
        {
            if (_hubCliente != null) return;

            _hubCliente = new HubConnectionBuilder()
                .WithUrl(TransporteService.HubUrl, ApiHttp.ConfigurarHub)
                .WithAutomaticReconnect()
                .Build();

            _hubCliente.On<SolicitudFleteDto>("SolicitudAceptada", async solicitud =>
            {
                if (solicitud.ClienteId != SesionUsuario.UsuarioId) return;
                await MainThread.InvokeOnMainThreadAsync(async () => await ShowSolicitudRouteOnMap(solicitud));
            });

            try
            {
                await _hubCliente.StartAsync();
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"Hub start failed: {ex}");
            }
        }

        // Muestra en el mapa la solicitud aceptada: pins, ruta (o fallback) y notificación al usuario
        private async Task ShowSolicitudRouteOnMap(SolicitudFleteDto solicitud)
        {
            _solicitudActivaId = solicitud.SolicitudFleteId;
            try { await MostrarDialogoAsync("Viaje aceptado", "Tu viaje fue aceptado. El conductor está en camino.", TipoDialogoMueve.Exito); } catch { }

            mapCliente.Pins.Clear();
            mapCliente.MapElements.Clear();

            var origen = new Location(solicitud.LatitudOrigen, solicitud.LongitudOrigen);
            var destino = new Location(solicitud.LatitudDestino, solicitud.LongitudDestino);
            mapCliente.Pins.Add(new Pin { Label = "Origen: " + solicitud.DireccionOrigen, Location = origen });
            mapCliente.Pins.Add(new Pin { Label = "Destino: " + solicitud.DireccionDestino, Location = destino });

            try
            {
                var puntos = await _directionsService.GetRoutePointsAsync(solicitud.LatitudOrigen, solicitud.LongitudOrigen, solicitud.LatitudDestino, solicitud.LongitudDestino);
                var linea = new Polyline { StrokeColor = Colors.Orange, StrokeWidth = 8 };
                if (puntos != null && puntos.Count > 0)
                {
                    foreach (var p in puntos) linea.Geopath.Add(p);
                }
                if (linea.Geopath.Count > 1)
                    mapCliente.MapElements.Add(linea);
                mapCliente.MoveToRegion(MapSpan.FromCenterAndRadius(origen, Distance.FromKilometers(2)));
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"Error mostrando ruta en mapa: {ex}");
                try { await MostrarDialogoAsync("Ruta no disponible", "No se pudo calcular la ruta por calles. Se muestran las ubicaciones del viaje.", TipoDialogoMueve.Advertencia); } catch { }
                mapCliente.MoveToRegion(MapSpan.FromCenterAndRadius(origen, Distance.FromKilometers(2)));
            }
        }

        private async void ChatItem_Clicked(object? sender, EventArgs e)
        {
            if (_solicitudActivaId == null)
            {
                await MostrarDialogoAsync("Chat", "No hay una solicitud activa para chatear.", TipoDialogoMueve.Informacion);
                return;
            }

            if (_hubCliente == null)
            {
                await MostrarDialogoAsync("Chat", "No hay conexión al servidor de mensajes.", TipoDialogoMueve.Error);
                return;
            }

            var group = $"solicitud-{_solicitudActivaId}";
            var user = Preferences.Get("Nombre", "Cliente");
            var chatPage = _chatPageFactory.Create(_hubCliente, group, user);
            await Navigation.PushAsync(chatPage);
        }

        protected override async void OnAppearing()
        {
            base.OnAppearing();

            var status = await Permissions.CheckStatusAsync<Permissions.LocationWhenInUse>();
            if (status != PermissionStatus.Granted)
            {
                status = await Permissions.RequestAsync<Permissions.LocationWhenInUse>();
            }

            if (status == PermissionStatus.Granted)
            {
                try
                {
                    var request = new GeolocationRequest(GeolocationAccuracy.Medium, TimeSpan.FromSeconds(10));
                    var location = await Geolocation.Default.GetLocationAsync(request);
                    if (location != null)
                    {
                        Preferences.Set("UltimaLat", location.Latitude);
                        Preferences.Set("UltimaLon", location.Longitude);
                        mapCliente.MoveToRegion(MapSpan.FromCenterAndRadius(new Location(location.Latitude, location.Longitude), Distance.FromKilometers(5)));
                    }
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"No se pudo obtener ubicación: {ex}");
                }
            }
            // Inicializar conexión SignalR para recibir actualizaciones del conductor
            try
            {
                await InitializeHubAsync();
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"Error SignalR cliente: {ex}");
            }
        }

        protected override async void OnDisappearing()
        {
            base.OnDisappearing();
            try
            {
                if (_hubCliente != null)
                {
                    // dejar el grupo de la solicitud activa antes de desconectar
                    try
                    {
                        if (_solicitudActivaId != null && _hubCliente.State == HubConnectionState.Connected)
                        {
                            await _hubCliente.SendAsync("LeaveGroup", $"solicitud-{_solicitudActivaId}");
                        }
                    }
                    catch (Exception ex)
                    {
                        System.Diagnostics.Debug.WriteLine($"Error al salir del grupo: {ex}");
                    }

                    await _hubCliente.StopAsync();
                    await _hubCliente.DisposeAsync();
                    _hubCliente = null;
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"Error stopping hub cliente: {ex}");
            }
        }

        // Badge de chat gestionado por SignalR (UnreadCountUpdated)           

        private async void AbrirRegistro_Clicked(object? sender, EventArgs e)
        {
            if (Handler?.MauiContext is not { } mauiContext)
                return;

            var usuarioService = mauiContext.Services.GetRequiredService<UsuarioService>();

            await Navigation.PushAsync(new RegistroPage(usuarioService));
        }
        private async void VerMapa_Clicked(object? sender, EventArgs e)
        {
            await MostrarDialogoAsync("Mapa", "Aquí se abrirá el mapa interactivo.", TipoDialogoMueve.Informacion);
        }
        private async void BuscarDestino_Clicked(object? sender, EventArgs e)
        {
            var texto = txtDestino.Text?.Trim();
            if (string.IsNullOrEmpty(texto))
            {
                await MostrarDialogoAsync("Falta el destino", "Ingresá un destino para continuar.", TipoDialogoMueve.Advertencia);
                return;
            }

            await OcultarTecladoAsync();
            listaSugerencias.IsVisible = false;

            try
            {
                var locations = await Geocoding.Default.GetLocationsAsync(texto);
                var loc = locations?.FirstOrDefault();
                if (loc == null)
                {
                    await MostrarDialogoAsync("Ubicación no encontrada", "No se encontró la ubicación indicada.", TipoDialogoMueve.Advertencia);
                    return;
                }

                await ActualizarDestinoAsync(new Location(loc.Latitude, loc.Longitude), texto);
            }
            catch (Exception ex)
            {
                await MostrarDialogoAsync("No se pudo buscar", "No se pudo buscar el destino. Intentá de nuevo.", TipoDialogoMueve.Error);
                System.Diagnostics.Debug.WriteLine(ex);
            }
        }

        private async void BuscarOrigen_Clicked(object? sender, EventArgs e)
        {
            var texto = txtOrigen.Text?.Trim();
            if (string.IsNullOrEmpty(texto))
            {
                await MostrarDialogoAsync("Falta el origen", "Ingresá un origen para continuar.", TipoDialogoMueve.Advertencia);
                return;
            }

            await OcultarTecladoAsync();
            listaSugerenciasOrigen.IsVisible = false;

            try
            {
                var locations = await Geocoding.Default.GetLocationsAsync(texto);
                var loc = locations?.FirstOrDefault();
                if (loc == null)
                {
                    await MostrarDialogoAsync("Ubicación no encontrada", "No se encontró la ubicación indicada.", TipoDialogoMueve.Advertencia);
                    return;
                }

                _ultimoOrigen = new Location(loc.Latitude, loc.Longitude);
                lblOrigenResumen.Text = texto;
                await ActualizarTrayectoAsync();
            }
            catch (Exception ex)
            {
                await MostrarDialogoAsync("No se pudo buscar", "No se pudo buscar el origen. Intentá de nuevo.", TipoDialogoMueve.Error);
                System.Diagnostics.Debug.WriteLine(ex);
            }
        }
        private async void BorrarOrigen_Clicked(object? sender, EventArgs e)
        {
            _debounceCtsOrigen?.Cancel();
            listaSugerenciasOrigen.IsVisible = false;
            _origenDescripcionSeleccionada = string.Empty;
            txtOrigen.Text = string.Empty;
            _ultimoOrigen = null; // vuelve a usar "Mi ubicación actual"
            lblOrigenResumen.Text = string.Empty;
            await ActualizarTrayectoAsync();
        }

        private async void BorrarDestino_Clicked(object? sender, EventArgs e)
        {
            _debounceCtsDestino?.Cancel();
            listaSugerencias.IsVisible = false;
            _destinoDescripcionSeleccionada = string.Empty;
            txtDestino.Text = string.Empty;
            _ultimoDestino = null;
            lblDestinoResumen.Text = string.Empty;
            await ActualizarTrayectoAsync();
        }
        private async void CerrarSesion_Tapped(
            object? sender,
            TappedEventArgs e)
        {
            bool salir = await MueveDialog.ConfirmarAsync(
                this,
                "Cerrar sesión",
                "¿Deseás cerrar sesión?",
                "Sí, cerrar",
                "Cancelar",
                TipoDialogoMueve.Advertencia);

            if (!salir)
                return;

            if (Application.Current is { } app && app.Windows.Count > 0)
            {
                app.Windows[0].Page = new NavigationPage(new LoginPage());
            }
        }
        private void AbrirMenu_Tapped(object? sender, TappedEventArgs e)
        {
            fondoOscuro.IsVisible = true;
            panelMenu.IsVisible = true;
        }

        private void CerrarMenu_Tapped(object? sender, TappedEventArgs e)
        {
            fondoOscuro.IsVisible = false;
            panelMenu.IsVisible = false;
        }

        private async void MiCuenta_Tapped(object? sender, TappedEventArgs e)
        {
            CerrarMenu_Tapped(sender, e);
            await Navigation.PushAsync(new CuentaPage());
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

        private async Task ActualizarDestinoAsync(Location destino, string etiqueta)
        {
            _ultimoDestino = destino;
            lblDestinoResumen.Text = etiqueta;
            await ActualizarTrayectoAsync();
        }
        

        private async void TxtOrigen_TextChanged(object? sender, TextChangedEventArgs e)
        {
            if (e.NewTextValue == _origenDescripcionSeleccionada)
                return;

            _debounceCtsOrigen?.Cancel();
            _debounceCtsOrigen = new CancellationTokenSource();
            var token = _debounceCtsOrigen.Token;
            var texto = e.NewTextValue;

            try { await Task.Delay(400, token); }
            catch (TaskCanceledException) { return; }

            if (token.IsCancellationRequested) return;

            var sugerencias = await _placesService.BuscarSugerenciasAsync(texto ?? string.Empty);
            if (token.IsCancellationRequested) return;

            listaSugerenciasOrigen.ItemsSource = sugerencias;
            listaSugerenciasOrigen.IsVisible = sugerencias.Count > 0;
        }

        private async void SugerenciaOrigen_Tapped(object? sender, TappedEventArgs e)
        {

            if (sender is not Grid grid || grid.BindingContext is not PlaceSuggestion sugerencia) 
                return;
            await OcultarTecladoAsync();

            _debounceCtsOrigen?.Cancel();
            listaSugerenciasOrigen.IsVisible = false;
            _origenDescripcionSeleccionada = sugerencia.Description;
            txtOrigen.Text = sugerencia.Description;

            var detalle = await _placesService.ObtenerDetalleAsync(sugerencia.PlaceId);
            if (detalle is null)
            {
                await MostrarDialogoAsync("Ubicación no disponible", "No se pudo obtener la ubicación seleccionada.", TipoDialogoMueve.Error);
                return;
            }

            _ultimoOrigen = new Location(detalle.Latitud, detalle.Longitud);
            lblOrigenResumen.Text = sugerencia.Description;
            await ActualizarTrayectoAsync();
        }

        private async void ElegirCarga_Clicked(object? sender, EventArgs e)
        {
            await Navigation.PushAsync(new SeleccionarCargaPage(cargas =>
            {
                _cargaSeleccionada = cargas;

                var total = cargas.Sum(c => c.Cantidad);
                lblCargaResumen.Text = total == 1 ? "1 ítem seleccionado" : $"{total} ítems seleccionados";
            }, _cargaSeleccionada));
        }
        private async void TxtDestino_TextChanged(object? sender, TextChangedEventArgs e)
        {
            if (e.NewTextValue == _destinoDescripcionSeleccionada)
                return;

            _debounceCtsDestino?.Cancel();
            _debounceCtsDestino = new CancellationTokenSource();
            var token = _debounceCtsDestino.Token;
            var texto = e.NewTextValue;

            try { await Task.Delay(400, token); }
            catch (TaskCanceledException) { return; }

            if (token.IsCancellationRequested) return;

            var sugerencias = await _placesService.BuscarSugerenciasAsync(texto ?? string.Empty);
            if (token.IsCancellationRequested) return;

            listaSugerencias.ItemsSource = sugerencias;
            listaSugerencias.IsVisible = sugerencias.Count > 0;
        }

        private async void SugerenciaDestino_Tapped(object? sender, TappedEventArgs e)
        {
            if (sender is not Grid grid || grid.BindingContext is not PlaceSuggestion sugerencia)
                return;
            await OcultarTecladoAsync();

            _debounceCtsDestino?.Cancel();
            listaSugerencias.IsVisible = false;
            _destinoDescripcionSeleccionada = sugerencia.Description;
            txtDestino.Text = sugerencia.Description;

            var detalle = await _placesService.ObtenerDetalleAsync(sugerencia.PlaceId);
            if (detalle is null)
            {
                await MostrarDialogoAsync("Ubicación no disponible", "No se pudo obtener la ubicación seleccionada.", TipoDialogoMueve.Error);
                return;
            }

            await ActualizarDestinoAsync(new Location(detalle.Latitud, detalle.Longitud), sugerencia.Description);
        }
        private async void Solicitar_Clicked(object? sender, EventArgs e)
        {
            if (sender is Button btn && btn.CommandParameter is Models.VehiculoModel vm)
            {
                if (_ultimoDestino == null)
                {
                    await MostrarDialogoAsync("Falta el destino", "Primero buscá y seleccioná un destino.", TipoDialogoMueve.Advertencia);
                    return;
                }

                if (_cargaSeleccionada.Count == 0)
                {
                    await MostrarDialogoAsync("Falta la carga", "Primero indicá qué vas a trasladar.", TipoDialogoMueve.Advertencia);
                    return;
                }
                var promocion = await _transporteService.ObtenerPromocionPrimerViajeAsync(SesionUsuario.UsuarioId);
                var detallePromocion = promocion?.Disponible == true
                    ? $"\n\n¡Promo de bienvenida! {promocion.Mensaje}"
                    : string.Empty;
                bool confirmar = await MueveDialog.ConfirmarAsync(
                    this,
                    "Confirmar solicitud",
                    $"Tarifa para {vm.Nombre}: ${vm.Precio:N0}.{detallePromocion}\n\n¿Querés solicitarlo?",
                    "Sí, solicitar",
                    "Cancelar",
                    TipoDialogoMueve.Informacion);
                if (!confirmar) return;

                var origenLat = _ultimoOrigen?.Latitude ?? Preferences.Get("UltimaLat", 0.0);
                var origenLon = _ultimoOrigen?.Longitude ?? Preferences.Get("UltimaLon", 0.0);

                var request = new CrearSolicitudFleteRequest
                {
                    ClienteId = SesionUsuario.UsuarioId,
                    DireccionOrigen = !string.IsNullOrWhiteSpace(lblOrigenResumen.Text) ? lblOrigenResumen.Text : "Mi ubicación",
                    LatitudOrigen = origenLat,
                    LongitudOrigen = origenLon,
                    DireccionDestino = !string.IsNullOrWhiteSpace(lblDestinoResumen.Text) ? lblDestinoResumen.Text : string.Empty,
                    LatitudDestino = _ultimoDestino.Latitude,
                    LongitudDestino = _ultimoDestino.Longitude,
                    DistanciaKm = TransporteService.HaversineDistanceKm(origenLat, origenLon, _ultimoDestino.Latitude, _ultimoDestino.Longitude),
                    Cargas = _cargaSeleccionada
                };

                try
                {
                    var resultado = await _transporteService.CrearSolicitud(request);
                    if (resultado != null)
                    {
                        _solicitudActivaId = resultado.SolicitudFleteId;
                        var precioCliente = resultado.PrecioCliente > 0 ? resultado.PrecioCliente : resultado.Precio;
                        var mensaje = $"Solicitud creada. Importe a pagar: ${precioCliente:N0}.";
                        if (resultado.DescuentoPromocional > 0)
                            mensaje += $"\n\nPromo aplicada: ahorraste ${resultado.DescuentoPromocional:N0}.";
                        await MostrarDialogoAsync("Solicitud creada", mensaje, TipoDialogoMueve.Exito);
                        // Unirse al grupo de la solicitud para recibir actualizaciones del conductor
                        if (_hubCliente != null && _hubCliente.State == HubConnectionState.Connected)
                        {
                            try
                            {
                                await _hubCliente.SendAsync("JoinGroup", $"solicitud-{_solicitudActivaId}");
                            }
                            catch (Exception ex)
                            {
                                System.Diagnostics.Debug.WriteLine($"No se pudo unir al grupo de la solicitud: {ex}");
                            }
                        }
                    }
                    else
                    {
                        await MostrarDialogoAsync("No se pudo crear", "No se pudo crear la solicitud.", TipoDialogoMueve.Error);
                    }
                }
                catch (Exception ex)
                {
                    await MostrarDialogoAsync("No se pudo crear", "Error al crear la solicitud.", TipoDialogoMueve.Error);
                    System.Diagnostics.Debug.WriteLine(ex);
                }
            }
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
        private void ElegirOrigenEnMapa_Clicked(object? sender, EventArgs e) => EntrarModoMapa(esOrigen: true);


        private void ElegirDestinoEnMapa_Clicked(object? sender, EventArgs e) => EntrarModoMapa(esOrigen: false);

        private void EntrarModoMapa(bool esOrigen)
        {
            _ = OcultarTecladoAsync();
            _eligiendoOrigenEnMapa = esOrigen;
            _eligiendoDestinoEnMapa = !esOrigen;

            txtOrigen.Unfocus();
            txtDestino.Unfocus();
            listaSugerenciasOrigen.IsVisible = false;
            listaSugerencias.IsVisible = false;

            lblModoMapa.Text = esOrigen
                ? "Mové el mapa para ubicar el ORIGEN"
                : "Mové el mapa para ubicar el DESTINO";

            panelPrincipal.IsVisible = false;   // se oculta del todo, no solo se baja
            pinCentral.IsVisible = true;
            barraConfirmarUbicacion.IsVisible = true;
        }

        private void SalirModoMapa()
        {
            _eligiendoOrigenEnMapa = false;
            _eligiendoDestinoEnMapa = false;

            pinCentral.IsVisible = false;
            barraConfirmarUbicacion.IsVisible = false;

            _panelColapsado = false;
            panelPrincipal.TranslationY = 0;
            panelPrincipal.IsVisible = true;
        }

        private void CancelarUbicacionMapa_Clicked(object? sender, EventArgs e) => SalirModoMapa();

        private async void ConfirmarUbicacionMapa_Clicked(object? sender, EventArgs e)
        {
            var centro = mapCliente.VisibleRegion?.Center;            
            if (centro is null)
            {
                await MostrarDialogoAsync("Ubicación no disponible", "Mové el mapa un poco e intentá de nuevo.", TipoDialogoMueve.Advertencia);
                return;
            }

            string etiqueta = $"Lat {centro.Latitude:0.0000}, Lon {centro.Longitude:0.0000}";
            try
            {
                var placemarks = await Geocoding.Default.GetPlacemarksAsync(centro);
                var lugar = placemarks?.FirstOrDefault();
                if (lugar != null)
                {
                    etiqueta = $"{lugar.Thoroughfare} {lugar.SubThoroughfare}, {lugar.Locality}".Trim(' ', ',');
                    if (string.IsNullOrWhiteSpace(etiqueta)) etiqueta = $"Lat {centro.Latitude:0.0000}, Lon {centro.Longitude:0.0000}";
                }
            }
            catch { /* si falla la geocodificación inversa, usamos las coordenadas igual */ }

            if (_eligiendoOrigenEnMapa)
            {
                _ultimoOrigen = centro;
                lblOrigenResumen.Text = etiqueta;
                _origenDescripcionSeleccionada = etiqueta;
                txtOrigen.Text = etiqueta;
                await ActualizarTrayectoAsync();
            }
            else if (_eligiendoDestinoEnMapa)
            {
                _destinoDescripcionSeleccionada = etiqueta;
                txtDestino.Text = etiqueta;
                await ActualizarDestinoAsync(centro, etiqueta);
            }

            SalirModoMapa();
        }
        private async Task ActualizarTrayectoAsync()
        {
            var version = ++_trayectoVersion;
            var origen = _ultimoOrigen;
            if (origen == null)
            {
                var lat = Preferences.Get("UltimaLat", 0.0);
                var lon = Preferences.Get("UltimaLon", 0.0);
                if (lat != 0 || lon != 0)
                {
                    origen = new Location(lat, lon);
                    if (string.IsNullOrWhiteSpace(lblOrigenResumen.Text))
                        lblOrigenResumen.Text = "Mi ubicación actual";
                }
            }

            mapCliente.Pins.Clear();
            mapCliente.MapElements.Clear();

            if (origen != null)
                mapCliente.Pins.Add(new Pin { Label = "Origen: " + lblOrigenResumen.Text, Location = origen });

            if (_ultimoDestino != null)
                mapCliente.Pins.Add(new Pin { Label = "Destino: " + lblDestinoResumen.Text, Location = _ultimoDestino });

            // Si todavía falta uno de los dos puntos, solo centramos en el que haya
            if (origen == null || _ultimoDestino == null)
            {
                var unico = _ultimoDestino ?? origen;
                if (unico != null)
                    mapCliente.MoveToRegion(MapSpan.FromCenterAndRadius(unico, Distance.FromKilometers(5)));
                return;
            }

            try
            {
                var puntos = await _directionsService.GetRoutePointsAsync(
                    origen.Latitude, origen.Longitude,
                    _ultimoDestino.Latitude, _ultimoDestino.Longitude);

                // Si el usuario cambió origen o destino mientras se pedía la ruta,
                // se descarta el resultado anterior.
                if (version != _trayectoVersion)
                    return;

                if (puntos is { Count: > 1 })
                {
                    var ruta = new Polyline { StrokeColor = Colors.Orange, StrokeWidth = 8 };
                    foreach (var punto in puntos)
                        ruta.Geopath.Add(punto);
                    mapCliente.MapElements.Add(ruta);
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"No se pudo calcular la ruta de cotización: {ex}");
            }

            var distanciaKm = TransporteService.HaversineDistanceKm(
                origen.Latitude, origen.Longitude,
                _ultimoDestino.Latitude, _ultimoDestino.Longitude);

            var centro = new Location(
                (origen.Latitude + _ultimoDestino.Latitude) / 2,
                (origen.Longitude + _ultimoDestino.Longitude) / 2);

            var radioKm = Math.Max(distanciaKm * 0.75, 0.5);
            mapCliente.MoveToRegion(MapSpan.FromCenterAndRadius(centro, Distance.FromKilometers(radioKm)));
        }
        private (double lat, double lon) ObtenerOrigen()
        {
            return (
                _ultimoOrigen?.Latitude ?? Preferences.Get("UltimaLat", 0.0),
                _ultimoOrigen?.Longitude ?? Preferences.Get("UltimaLon", 0.0));
        }

        private async void CalcularTarifa_Clicked(object? sender, EventArgs e)
        {
            await OcultarTecladoAsync();
            if (_ultimoDestino is not { } destino)
            {
                await MostrarDialogoAsync("Falta el destino", "Primero buscá y seleccioná un destino.", TipoDialogoMueve.Advertencia);
                return;
            }

            if (_cargaSeleccionada.Count == 0)
            {
                await MostrarDialogoAsync("Falta la carga", "Primero indicá qué vas a trasladar.", TipoDialogoMueve.Advertencia);
                return;
            }

            var (origenLat, origenLon) = ObtenerOrigen();
            if (origenLat == 0 && origenLon == 0)
            {
                await MostrarDialogoAsync("Falta el origen", "Indicá el origen del viaje.", TipoDialogoMueve.Advertencia);
                return;
            }

            var distanciaKm = Math.Max(
                TransporteService.HaversineDistanceKm(origenLat, origenLon, destino.Latitude, destino.Longitude),
                0.1);

            btnCalcularTarifa.IsEnabled = false;
            try
            {
                var cotizacion = await _transporteService.CotizarAsync(distanciaKm, "Inmediato", _cargaSeleccionada);
                if (cotizacion == null)
                {
                    await MostrarDialogoAsync("No se pudo calcular", "No se pudo calcular la tarifa. Probá de nuevo.", TipoDialogoMueve.Error);
                    return;
                }

                _cotizacionVm.Cargar(cotizacion, distanciaKm);
                btnCalcularTarifa.Text = "Recalcular tarifa";
                await MostrarCotizacionAsync();
            }
            finally
            {
                btnCalcularTarifa.IsEnabled = true;
            }
        }

        private async Task MostrarCotizacionAsync()
        {
            sheetCotizacion.TranslationY = Math.Max(Height, 700);
            fondoCotizacion.IsVisible = true;
            sheetCotizacion.IsVisible = true;
            await sheetCotizacion.TranslateToAsync(0, 0, 300, Easing.CubicOut);
        }

        private async Task OcultarCotizacionAsync()
        {
            if (!sheetCotizacion.IsVisible)
                return;

            await sheetCotizacion.TranslateToAsync(0, Math.Max(Height, 700), 250, Easing.CubicIn);
            sheetCotizacion.IsVisible = false;
            fondoCotizacion.IsVisible = false;
        }

        private void OpcionVehiculo_Tapped(object? sender, TappedEventArgs e)
        {
            if (sender is BindableObject bo && bo.BindingContext is CotizacionVehiculo opcion)
                _cotizacionVm.Seleccionar(opcion);
        }

        private async void CerrarCotizacion_Tapped(object? sender, TappedEventArgs e)
        {
            await OcultarCotizacionAsync();
        }

        private async void SheetCotizacion_Swiped(object? sender, SwipedEventArgs e)
        {
            await OcultarCotizacionAsync();
        }

        private async void ConfirmarFlete_Clicked(object? sender, EventArgs e)
        {
            if (_cotizacionVm.Seleccionado is not { } elegido || _ultimoDestino is not { } destino)
                return;

            _cotizacionVm.EstaProcesando = true;
            try
            {
                // Si ya tiene un viaje activo no se crea otro: se lo lleva a ese viaje
                var activo = await _transporteService.ObtenerViajeActivoDeCliente(SesionUsuario.UsuarioId);
                if (activo != null)
                {
                    await OcultarCotizacionAsync();
                    await Navigation.PushAsync(new ViajeClientePage(activo.SolicitudFleteId));
                    return;
                }

                var (origenLat, origenLon) = ObtenerOrigen();

                var request = new CrearSolicitudFleteRequest
                {
                    ClienteId = SesionUsuario.UsuarioId,
                    TipoServicio = "Inmediato",
                    TipoVehiculo = elegido.TipoVehiculo,
                    DireccionOrigen = !string.IsNullOrWhiteSpace(lblOrigenResumen.Text) ? lblOrigenResumen.Text : "Mi ubicación",
                    LatitudOrigen = origenLat,
                    LongitudOrigen = origenLon,
                    DireccionDestino = !string.IsNullOrWhiteSpace(lblDestinoResumen.Text) ? lblDestinoResumen.Text : string.Empty,
                    LatitudDestino = destino.Latitude,
                    LongitudDestino = destino.Longitude,
                    DistanciaKm = _cotizacionVm.DistanciaKm,
                    Cargas = _cargaSeleccionada
                };

                var resultado = await _transporteService.CrearSolicitud(request);
                if (resultado == null)
                {
                    await MostrarDialogoAsync("No se pudo crear", "No se pudo crear la solicitud.", TipoDialogoMueve.Error);
                    return;
                }

                _solicitudActivaId = resultado.SolicitudFleteId;

                await OcultarCotizacionAsync();
                await Navigation.PushAsync(new ViajeClientePage(resultado.SolicitudFleteId));
            }
            finally
            {
                _cotizacionVm.EstaProcesando = false;
            }
        }

        private async Task VerificarViajeActivoAsync()
        {
            if (_viajeActivoVerificado)
                return;

            _viajeActivoVerificado = true;

            var activo = await _transporteService.ObtenerViajeActivoDeCliente(SesionUsuario.UsuarioId);
            if (activo != null)
                await Navigation.PushAsync(new ViajeClientePage(activo.SolicitudFleteId));
        }

        private Task MostrarDialogoAsync(string titulo, string mensaje, TipoDialogoMueve tipo) =>
            MueveDialog.MostrarAsync(this, titulo, mensaje, tipo);

        private async Task OcultarTecladoAsync()
        {
            try
            {
                await txtOrigen.HideSoftInputAsync(CancellationToken.None);
                await txtDestino.HideSoftInputAsync(CancellationToken.None);
            }
            catch { }

            txtOrigen.Unfocus();
            txtDestino.Unfocus();
        }
    }
}
