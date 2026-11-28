using System.Globalization;
using AppFletesMueve.Models;
using AppFletesMueve.Services;
using Microsoft.Maui.Controls.Shapes;

namespace AppFletesMueve.Views;

public class ViajesPage : ContentPage
{
    private readonly bool _esConductor;
    private readonly TransporteService _transporteService;
    private readonly VerticalStackLayout _lista = new() { Spacing = 12, Padding = new Thickness(16) };
    private readonly DatePicker _fechaDesde;
    private readonly DatePicker _fechaHasta;

    public ViajesPage(bool esConductor, TransporteService? transporteService = null)
    {
        _esConductor = esConductor;
        _transporteService = transporteService ?? new TransporteService();
        NavigationPage.SetHasNavigationBar(this, false);
        BackgroundColor = Color.FromArgb("#F5F5F5");

        var hoy = DateTime.Today;
        _fechaDesde = CrearSelectorFecha(hoy.AddDays(-13), hoy.AddDays(-89), hoy);
        _fechaHasta = CrearSelectorFecha(hoy, hoy.AddDays(-89), hoy);

        var raiz = new Grid
        {
            RowDefinitions =
            {
                new RowDefinition(GridLength.Auto),
                new RowDefinition(GridLength.Star)
            }
        };
        raiz.Add(SeccionesUi.Cabecera("Mis viajes"), 0, 0);
        raiz.Add(new ScrollView
        {
            Content = new VerticalStackLayout
            {
                Spacing = 0,
                Children = { CrearFiltro(), _lista }
            }
        }, 0, 1);
        Content = raiz;
    }

    protected override async void OnAppearing()
    {
        base.OnAppearing();
        await CargarAsync();
    }

    private async Task CargarAsync()
    {
        _lista.Clear();
        _lista.Add(new ActivityIndicator { IsRunning = true, Color = Color.FromArgb("#E65100"), HorizontalOptions = LayoutOptions.Center });

        List<SolicitudFleteDto> viajes;
        if (_esConductor)
        {
            var conductor = await _transporteService.ObtenerConductorPorUsuario(SesionUsuario.UsuarioId);
            viajes = conductor is null
                ? new List<SolicitudFleteDto>()
                : await _transporteService.ObtenerHistorialConductorAsync(conductor.ConductorId, _fechaDesde.Date, _fechaHasta.Date);
        }
        else
        {
            viajes = await _transporteService.ObtenerHistorialClienteAsync(SesionUsuario.UsuarioId, _fechaDesde.Date, _fechaHasta.Date);
        }

        _lista.Clear();
        if (viajes.Count == 0)
        {
            _lista.Add(new Label
            {
                Text = "No hay viajes en el período seleccionado.",
                TextColor = Color.FromArgb("#757575"),
                HorizontalTextAlignment = TextAlignment.Center,
                Margin = new Thickness(0, 30, 0, 0)
            });
            return;
        }

        foreach (var viaje in viajes)
            _lista.Add(CrearTarjeta(viaje, _esConductor));
    }

    private View CrearFiltro()
    {
        var ultimasDosSemanas = new Button
        {
            Text = "Últimas 2 semanas",
            BackgroundColor = Colors.White,
            TextColor = Color.FromArgb("#E65100"),
            BorderColor = Color.FromArgb("#E65100"),
            BorderWidth = 1,
            CornerRadius = 14,
            FontAttributes = FontAttributes.Bold,
            HeightRequest = 42
        };
        ultimasDosSemanas.Clicked += async (_, _) =>
        {
            _fechaDesde.Date = DateTime.Today.AddDays(-13);
            _fechaHasta.Date = DateTime.Today;
            await CargarAsync();
        };

        var aplicar = new Button
        {
            Text = "Consultar",
            BackgroundColor = Color.FromArgb("#E65100"),
            TextColor = Colors.White,
            CornerRadius = 14,
            FontAttributes = FontAttributes.Bold,
            HeightRequest = 42
        };
        aplicar.Clicked += async (_, _) =>
        {
            if (_fechaDesde.Date > _fechaHasta.Date)
            {
                await MueveDialog.MostrarAsync(this, "Fechas", "La fecha inicial debe ser anterior a la final.", TipoDialogoMueve.Advertencia);
                return;
            }
            await CargarAsync();
        };

        var fechas = new Grid
        {
            ColumnDefinitions = new ColumnDefinitionCollection { new(GridLength.Star), new(GridLength.Star) },
            ColumnSpacing = 10
        };
        fechas.Add(CrearCampoFecha("Desde", _fechaDesde), 0, 0);
        fechas.Add(CrearCampoFecha("Hasta", _fechaHasta), 1, 0);

        var acciones = new Grid
        {
            ColumnDefinitions = new ColumnDefinitionCollection { new(GridLength.Star), new(GridLength.Star) },
            ColumnSpacing = 10
        };
        acciones.Add(ultimasDosSemanas, 0, 0);
        acciones.Add(aplicar, 1, 0);

        return new Border
        {
            BackgroundColor = Colors.White,
            Stroke = Color.FromArgb("#F0D5C8"),
            StrokeShape = new RoundRectangle { CornerRadius = new CornerRadius(16) },
            Margin = new Thickness(16, 16, 16, 0),
            Padding = 14,
            Content = new VerticalStackLayout
            {
                Spacing = 10,
                Children =
                {
                    new Label { Text = "Período", FontSize = 16, FontAttributes = FontAttributes.Bold, TextColor = Color.FromArgb("#212121") },
                    new Label { Text = "Consultá hasta 90 días anteriores.", FontSize = 12, TextColor = Color.FromArgb("#757575") },
                    fechas,
                    acciones
                }
            }
        };
    }

    private static DatePicker CrearSelectorFecha(DateTime fecha, DateTime minimo, DateTime maximo) => new()
    {
        Date = fecha,
        MinimumDate = minimo,
        MaximumDate = maximo,
        Format = "dd/MM/yyyy",
        TextColor = Color.FromArgb("#212121")
    };

    private static View CrearCampoFecha(string titulo, DatePicker selector) => new VerticalStackLayout
    {
        Spacing = 2,
        Children =
        {
            new Label { Text = titulo, FontSize = 12, FontAttributes = FontAttributes.Bold, TextColor = Color.FromArgb("#757575") },
            selector
        }
    };

    private Border CrearTarjeta(SolicitudFleteDto viaje, bool esConductor)
    {
        var colorEstado = viaje.Estado switch
        {
            "Completada" => "#2E7D32",
            "Cancelada" => "#C62828",
            _ => "#E65100"
        };
        var rol = viaje.ConductorNombre ?? "Esperando conductor";
        var fecha = viaje.FechaSolicitud.ToLocalTime().ToString("dd/MM/yyyy · HH:mm");
        var importe = esConductor || viaje.PrecioCliente <= 0 ? viaje.Precio : viaje.PrecioCliente;
        var precio = importe.ToString("C0", CultureInfo.GetCultureInfo("es-AR"));

        var contenido = new VerticalStackLayout
        {
            Spacing = 6,
            Children =
            {
                CrearFila(
                    new Label { Text = fecha, TextColor = Color.FromArgb("#757575"), FontSize = 13 },
                    new Label { Text = viaje.Estado, TextColor = Color.FromArgb(colorEstado), FontAttributes = FontAttributes.Bold }),
                new Label { Text = viaje.DireccionOrigen, TextColor = Color.FromArgb("#212121"), FontAttributes = FontAttributes.Bold, LineBreakMode = LineBreakMode.TailTruncation },
                new Label { Text = $"Hasta: {viaje.DireccionDestino}", TextColor = Color.FromArgb("#555555"), LineBreakMode = LineBreakMode.TailTruncation },
                CrearFila(
                    new Label { Text = rol, TextColor = Color.FromArgb("#757575"), FontSize = 13, LineBreakMode = LineBreakMode.TailTruncation },
                    new Label { Text = precio, TextColor = Color.FromArgb("#212121"), FontAttributes = FontAttributes.Bold })
            }
        };

        if (!esConductor && EsViajeActivo(viaje.Estado))
        {
            var abrir = new Button
            {
                Text = "Ver viaje actual",
                BackgroundColor = Color.FromArgb("#E65100"),
                TextColor = Colors.White,
                CornerRadius = 12,
                FontAttributes = FontAttributes.Bold,
                Margin = new Thickness(0, 6, 0, 0)
            };
            abrir.Clicked += async (_, _) => await Navigation.PushAsync(new ViajeClientePage(viaje.SolicitudFleteId));
            contenido.Add(abrir);
        }

        return new Border
        {
            BackgroundColor = Colors.White,
            Stroke = Color.FromArgb("#E0E0E0"),
            StrokeShape = new RoundRectangle { CornerRadius = new CornerRadius(14) },
            Padding = 14,
            Content = contenido
        };
    }

    private static bool EsViajeActivo(string estado) => estado is "Pendiente" or "Aceptada" or "EnOrigen" or "EnCurso" or "EnDestino";

    private static Grid CrearFila(View izquierda, View derecha)
    {
        var fila = new Grid
        {
            ColumnDefinitions = new ColumnDefinitionCollection { new(GridLength.Star), new(GridLength.Auto) }
        };
        fila.Add(izquierda, 0, 0);
        fila.Add(derecha, 1, 0);
        return fila;
    }
}
