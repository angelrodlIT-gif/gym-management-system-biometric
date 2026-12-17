using BiometricApp;
using Gym_System.Core;
using Sistema_Gimnasio.Seguridad;
using System;
using System.Collections.Generic;
using System.Data;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;

namespace Sistema_Gimnasio
{
    /// <summary>
    /// Pantalla de recepción táctil: barra superior, tarjeta de última lectura, "Por cobrar" y "Entradas de hoy".
    /// Solo presentación y navegación: la decisión de acceso, el registro de entrada y el cobro siguen en
    /// ServicioAsistencia y PagoButWindow (sin lógica nueva de admisión).
    /// </summary>
    public partial class SistemaAcceso
    {
        private static readonly CultureInfo Mexico = CultureInfo.GetCultureInfo("es-MX");

        private const int DiasPorVencer = 3;
        private const string MotivoEntradaTrasCobro = "Entrada tras cobro de renovación en recepción";

        private bool _modoBloqueo;
        private DispatcherTimer _relojTimer;
        private int _ticsReloj;
        private bool _actualizandoActividad;
        private bool _tituloTrasCobro;

        // Última lectura mostrada en la tarjeta (para "Cobrar y dejar pasar")
        private long? _socioTarjeta;
        private string _origenTarjeta;

        // Rechazos por huella de esta sesión: la auditoría solo guarda los rechazos de entrada manual.
        private readonly List<RechazoSesion> _rechazosSesion = new List<RechazoSesion>();

        private List<SocioBusqueda> _catalogoSocios;
        private bool _cargandoCatalogo;

        private sealed class RechazoSesion
        {
            public long? IdMiembro { get; set; }
            public string Nombre { get; set; }
            public string Detalle { get; set; }
            public DateTime Fecha { get; set; }
        }

        internal sealed class SocioPorCobrar
        {
            public long Id { get; set; }
            public string Nombre { get; set; }
            public string Iniciales { get; set; }
            public string Subtitulo { get; set; }
            public string Clave { get; set; }
            public bool Urgente { get; set; }
        }

        internal sealed class EventoAccesoVista
        {
            public DateTime Fecha { get; set; }
            public string Hora { get; set; }
            public string Nombre { get; set; }
            public string Detalle { get; set; }
            public string Clave { get; set; }
        }

        private sealed class SocioBusqueda
        {
            public long Id { get; set; }
            public string Nombre { get; set; }
            public string Detalle { get; set; }
            public string Texto { get; set; }
        }

        private sealed class ActividadRecepcion
        {
            public List<SocioPorCobrar> Intentaron = new List<SocioPorCobrar>();
            public List<SocioPorCobrar> VencenHoy = new List<SocioPorCobrar>();
            public List<SocioPorCobrar> PorVencer = new List<SocioPorCobrar>();
            public List<EventoAccesoVista> Eventos = new List<EventoAccesoVista>();
        }

        // Hora local de este equipo (la regla de acceso la decide ServicioAsistencia con la hora del servidor).
        private static DateTime AhoraLocal()
        {
            return DateTime.UtcNow.ToLocalTime();
        }

        /// <summary>Modo "Bloquear · modo acceso": pantalla completa; salir exige la sesión de operador (ver MainWindow).</summary>
        public SistemaAcceso(bool modoBloqueo)
            : this()
        {
            _modoBloqueo = modoBloqueo;
            if (modoBloqueo)
            {
                WindowStyle = WindowStyle.None;
                ResizeMode = ResizeMode.NoResize;
                WindowState = WindowState.Maximized;
                btnSalirModoAcceso.Visibility = Visibility.Visible;
            }
        }

        private void InicializarPanelRecepcion()
        {
            ActualizarReloj();
            _relojTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            _relojTimer.Tick += RelojTimer_Tick;
            _relojTimer.Start();
            Loaded += (s, e) => RefrescarActividad();
        }

        private void DetenerPanelRecepcion()
        {
            if (_relojTimer != null)
            {
                _relojTimer.Stop();
                _relojTimer.Tick -= RelojTimer_Tick;
                _relojTimer = null;
            }
        }

        private void RelojTimer_Tick(object sender, EventArgs e)
        {
            ActualizarReloj();
            _ticsReloj++;
            if (_ticsReloj % 60 == 0)
            {
                RefrescarActividad();
            }
        }

        private void ActualizarReloj()
        {
            txtReloj.Text = AhoraLocal().ToString("HH:mm", Mexico);

            bool lectorAbierto;
            try
            {
                lectorAbierto = FingerprintManager.Instance.IsOpen;
            }
            catch (Exception)
            {
                lectorAbierto = false;
            }

            txtEstadoLector.Text = lectorAbierto ? "Lector conectado" : "Lector no detectado";
            dotLector.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, lectorAbierto ? "Ok" : "Bad");
        }

        // ---- Tarjeta de última lectura -------------------------------------------------------------------

        private static string Iniciales(string nombre)
        {
            if (string.IsNullOrWhiteSpace(nombre))
            {
                return string.Empty;
            }

            string[] palabras = nombre.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            return string.Concat(palabras.Take(2).Select(p => p.Substring(0, 1))).ToUpperInvariant();
        }

        private void PintarCabeceraLectura(string titulo, string icono, string claveFondo, string claveTexto)
        {
            txtTituloLectura.Text = titulo;
            txtIconoLectura.Text = icono;
            txtHoraLectura.Text = AhoraLocal().ToString("HH:mm", Mexico);
            bdCabeceraLectura.SetResourceReference(Border.BackgroundProperty, claveFondo);
            txtTituloLectura.SetResourceReference(TextBlock.ForegroundProperty, claveTexto);
            txtIconoLectura.SetResourceReference(TextBlock.ForegroundProperty, claveTexto);
        }

        private void OcultarAccionesTarjeta()
        {
            panelAccionRechazo.Visibility = Visibility.Collapsed;
            btnCobrarRenovacion.Visibility = Visibility.Collapsed;
            btnCobrarRenovacion.Content = "Cobrar renovación";
        }

        // Se invoca desde MostrarConsultando: estado de espera o de verificación en curso.
        private void ActualizarTarjetaEspera(string mensaje)
        {
            _socioTarjeta = null;
            _origenTarjeta = null;
            bool esperando = mensaje != null && mensaje.StartsWith("Esperando", StringComparison.Ordinal);
            PintarCabeceraLectura(esperando ? "Esperando lectura" : "Verificando…", "…", "Soft", "Ink2");
            txtHoraLectura.Text = string.Empty;
            txtIniciales.Text = string.Empty;
            OcultarAccionesTarjeta();
        }

        // Se invoca desde MostrarDecision con el resultado ya evaluado por ServicioAsistencia.
        private void ActualizarTarjetaDecision(ResultadoAcceso resultado)
        {
            DecisionAcceso decision = resultado.Decision;
            _socioTarjeta = decision.IdMiembro;
            _origenTarjeta = resultado.Origen;
            txtIniciales.Text = Iniciales(decision.NombreSocio);

            if (decision.PuedeAdmitir)
            {
                PintarCabeceraLectura(_tituloTrasCobro ? "Pagó y pasó" : "Acceso permitido", "✓", "OkBg", "Ok");
            }
            else if (decision.Estado == EstadoDecisionAcceso.DatosNoDisponibles)
            {
                PintarCabeceraLectura("Datos no disponibles", "!", "WarnBg", "Warn");
            }
            else
            {
                PintarCabeceraLectura("No puede pasar", "✕", "BadBg", "Bad");
            }

            _tituloTrasCobro = false;
            OcultarAccionesTarjeta();

            if (!decision.IdMiembro.HasValue)
            {
                return;
            }

            if (EsRechazoCobrable(decision))
            {
                panelAccionRechazo.Visibility = Visibility.Visible;
            }
            else if (decision.PuedeAdmitir && decision.FechaFin.HasValue
                     && (decision.FechaFin.Value.Date - DateTime.Today).Days <= DiasPorVencer)
            {
                btnCobrarRenovacion.Visibility = Visibility.Visible;
            }
        }

        // Solo vencido o sin plan se resuelve cobrando; no se cobra a un socio inexistente ni sin datos.
        private static bool EsRechazoCobrable(DecisionAcceso decision)
        {
            return decision != null && decision.IdMiembro.HasValue
                   && (decision.Estado == EstadoDecisionAcceso.Vencido || decision.Estado == EstadoDecisionAcceso.SinPlan);
        }

        // Un rechazo cobrable permanece en pantalla hasta que recepción elija "Cobrar y dejar pasar" o "No pasa".
        private static bool RequiereDecisionManual(ResultadoAcceso resultado)
        {
            return resultado != null && resultado.Decision != null && EsRechazoCobrable(resultado.Decision);
        }

        private void RegistrarLecturaRecepcion(ResultadoAcceso resultado)
        {
            DecisionAcceso decision = resultado.Decision;
            if (!decision.PuedeAdmitir && decision.Estado != EstadoDecisionAcceso.DatosNoDisponibles
                && resultado.Origen == OrigenAsistencia.Huella)
            {
                _rechazosSesion.Add(new RechazoSesion
                {
                    IdMiembro = decision.IdMiembro,
                    Nombre = decision.NombreSocio,
                    Detalle = decision.Motivo,
                    Fecha = AhoraLocal()
                });
            }

            RefrescarActividad();
        }

        private void NoPasa_Click(object sender, RoutedEventArgs e)
        {
            _coordinadorSolicitudes.Iniciar();
            MostrarConsultando("Esperando lectura de huella…");
            RefrescarActividad();
        }

        private void CobrarYPasar_Click(object sender, RoutedEventArgs e)
        {
            if (_socioTarjeta.HasValue)
            {
                AbrirCobro(_socioTarjeta.Value, true, _origenTarjeta);
            }
        }

        private void CobrarRenovacion_Click(object sender, RoutedEventArgs e)
        {
            if (_socioTarjeta.HasValue)
            {
                AbrirCobro(_socioTarjeta.Value, false, _origenTarjeta);
            }
        }

        private void CobrarLista_Click(object sender, RoutedEventArgs e)
        {
            object etiqueta = (sender as FrameworkElement)?.Tag;
            if (etiqueta == null)
            {
                return;
            }

            AbrirCobro(Convert.ToInt64(etiqueta, CultureInfo.InvariantCulture), false, null);
        }

        // ---- Cobro -----------------------------------------------------------------------------------------

        /// <summary>
        /// Abre el cobro táctil (PagoButWindow en modo táctil: mismo servicio y misma secuencia que el cobro de Miembros).
        /// Con <paramref name="dejarPasar"/>, solo si el cobro queda confirmado se vuelve a evaluar y se registra la entrada
        /// con el flujo existente de ServicioAsistencia; si no se confirma, no se registra nada.
        /// </summary>
        private void AbrirCobro(long idMiembro, bool dejarPasar, string origen)
        {
            PagoButWindow ventana;
            try
            {
                ventana = new PagoButWindow(idMiembro, true) { Owner = this };
            }
            catch (AutorizacionException ex)
            {
                MessageBox.Show(ex.Message, "Acceso denegado", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            catch (Exception ex)
            {
                MessageBox.Show("No se pudo abrir el cobro: " + ex.Message, "Cobro", MessageBoxButton.OK, MessageBoxImage.Error);
                return;
            }

            ventana.ShowDialog();
            _catalogoSocios = null;

            if (dejarPasar && ventana.CobroConfirmado && SesionOperador.EstaAutenticado)
            {
                RegistrarEntradaTrasCobro(idMiembro, origen);
                return;
            }

            RefrescarActividad();
        }

        private void RegistrarEntradaTrasCobro(long idMiembro, string origen)
        {
            _tituloTrasCobro = true;
            MostrarConsultando("Cobro confirmado. Verificando vigencia…");

            if (origen == OrigenAsistencia.Huella)
            {
                // Mismo flujo que una lectura de huella: evalúa con datos vigentes de SQL y registra si procede.
                EjecutarAcceso(() => ObtenerServicioAsistencia().RegistrarPorHuella(idMiembro), idMiembro, OrigenAsistencia.Huella, null);
            }
            else
            {
                string motivo = MotivoEntradaTrasCobro;
                EjecutarAcceso(() => ObtenerServicioAsistencia().RegistrarManual(idMiembro, motivo), idMiembro, OrigenAsistencia.Manual, null);
            }
        }

        // ---- Actividad: por cobrar y entradas de hoy ----------------------------------------------------------

        private void RefrescarActividad()
        {
            if (_actualizandoActividad || !IsLoaded && !IsInitialized)
            {
                return;
            }

            _actualizandoActividad = true;
            DateTime hoy = DateTime.Today;
            RechazoSesion[] rechazosSesion = _rechazosSesion.ToArray();

            Task.Run(() => CargarActividad(hoy, rechazosSesion)).ContinueWith(t =>
            {
                if (Dispatcher == null || Dispatcher.HasShutdownStarted)
                {
                    return;
                }

                Dispatcher.BeginInvoke((Action)(() =>
                {
                    _actualizandoActividad = false;
                    if (!IsLoaded || t.IsFaulted)
                    {
                        return;
                    }

                    AplicarActividad(t.Result);
                }));
            });
        }

        private static ActividadRecepcion CargarActividad(DateTime hoy, RechazoSesion[] rechazosSesion)
        {
            ActividadRecepcion actividad = new ActividadRecepcion();
            List<EventoAccesoVista> eventos = new List<EventoAccesoVista>();
            Dictionary<long, DataRow> socios = new Dictionary<long, DataRow>();
            Miembro_Conexion miembros = null;
            try
            {
                miembros = new Miembro_Conexion();
            }
            catch (Exception)
            {
                // Sin conexión no hay listas: la tarjeta de lectura sigue funcionando.
            }

            // Entradas del día
            try
            {
                ConsultaActividadAcceso consulta = new ConsultaActividadAcceso();
                foreach (EntradaAsistenciaDia entrada in consulta.ObtenerEntradasDelDia(hoy, 40))
                {
                    string detalle = entrada.Origen == OrigenAsistencia.Manual ? "Entrada manual"
                        : entrada.Origen == OrigenAsistencia.Contingencia ? "Carga de la hoja de contingencia"
                        : "Permitido";
                    if (entrada.RequiereRevision)
                    {
                        detalle += " · a revisar";
                    }

                    eventos.Add(new EventoAccesoVista
                    {
                        Fecha = entrada.FechaHora,
                        Hora = entrada.FechaHora.ToString("HH:mm", Mexico),
                        Nombre = entrada.Nombre,
                        Detalle = detalle,
                        Clave = entrada.RequiereRevision ? "warn" : "ok"
                    });
                }

                // Rechazos de entrada manual auditados (resultado DENEGADO) del día
                List<IntentoAccesoDenegado> denegados = consulta.ObtenerIntentosDenegados(hoy, 50);
                List<long> idsNuevos = denegados.Where(d => d.IdMiembro.HasValue).Select(d => d.IdMiembro.Value).Distinct().Take(12).ToList();
                if (miembros != null)
                {
                    foreach (long id in idsNuevos)
                    {
                        CargarSocio(miembros, id, socios);
                    }
                }

                foreach (IntentoAccesoDenegado d in denegados)
                {
                    DataRow fila;
                    string nombre = d.IdMiembro.HasValue && socios.TryGetValue(d.IdMiembro.Value, out fila)
                        ? Convert.ToString(fila["nombre"], CultureInfo.CurrentCulture)
                        : "Socio #" + (d.IdMiembro.HasValue ? d.IdMiembro.Value.ToString(CultureInfo.InvariantCulture) : "?");
                    eventos.Add(new EventoAccesoVista
                    {
                        Fecha = d.Fecha,
                        Hora = d.Fecha.ToString("HH:mm", Mexico),
                        Nombre = nombre,
                        Detalle = DescribirDecision(d.Decision),
                        Clave = "bad"
                    });
                }

                foreach (IntentoAccesoDenegado d in denegados)
                {
                    if (d.IdMiembro.HasValue)
                    {
                        AgregarIntento(actividad, socios, d.IdMiembro.Value, hoy);
                    }
                }
            }
            catch (Exception)
            {
                // Sin permiso o sin SQL: se muestra lo que sí se pudo leer.
            }

            // Rechazos por huella de esta sesión
            foreach (RechazoSesion r in rechazosSesion)
            {
                eventos.Add(new EventoAccesoVista
                {
                    Fecha = r.Fecha,
                    Hora = r.Fecha.ToString("HH:mm", Mexico),
                    Nombre = string.IsNullOrWhiteSpace(r.Nombre) ? "No identificado" : r.Nombre,
                    Detalle = r.Detalle,
                    Clave = "bad"
                });

                if (r.IdMiembro.HasValue && miembros != null)
                {
                    try
                    {
                        CargarSocio(miembros, r.IdMiembro.Value, socios);
                        AgregarIntento(actividad, socios, r.IdMiembro.Value, hoy);
                    }
                    catch (Exception)
                    {
                    }
                }
            }

            // Vencen hoy y por vencer (≤ 3 días)
            if (miembros != null)
            {
                try
                {
                    DataTable tabla = miembros.ObtenerSociosPorVencer(hoy, 0, DiasPorVencer);
                    foreach (DataRow fila in tabla.Rows)
                    {
                        DateTime fin = Convert.ToDateTime(fila["fechaFin"]);
                        EstadoVigencia estado = VigenciaVista.Evaluar(null, fin, hoy);
                        string plan = fila["NombreMembresia"] == DBNull.Value ? "Sin plan" : fila["NombreMembresia"].ToString();
                        string nombre = fila["nombre"].ToString();
                        SocioPorCobrar socio = new SocioPorCobrar
                        {
                            Id = Convert.ToInt64(fila["id"], CultureInfo.InvariantCulture),
                            Nombre = nombre,
                            Iniciales = Iniciales(nombre),
                            Subtitulo = plan + " · " + (fin.Date == hoy ? "vence hoy" : estado.Texto.ToLowerInvariant()),
                            Clave = fin.Date == hoy ? "warn" : "gray",
                            Urgente = false
                        };

                        if (fin.Date == hoy)
                        {
                            actividad.VencenHoy.Add(socio);
                        }
                        else
                        {
                            actividad.PorVencer.Add(socio);
                        }
                    }
                }
                catch (Exception)
                {
                    // Sin permiso de socios: las listas quedan vacías.
                }
            }

            actividad.Eventos = eventos.OrderByDescending(ev => ev.Fecha).Take(14).ToList();
            return actividad;
        }

        private static void CargarSocio(Miembro_Conexion miembros, long id, Dictionary<long, DataRow> socios)
        {
            if (socios.ContainsKey(id))
            {
                return;
            }

            DataTable dt = miembros.ObtenerUsuarioPorId(id);
            if (dt != null && dt.Rows.Count > 0)
            {
                socios[id] = dt.Rows[0];
            }
        }

        // Un rechazado sigue "por cobrar" mientras su vigencia no se haya renovado.
        private static void AgregarIntento(ActividadRecepcion actividad, Dictionary<long, DataRow> socios, long id, DateTime hoy)
        {
            DataRow fila;
            if (!socios.TryGetValue(id, out fila) || actividad.Intentaron.Any(s => s.Id == id))
            {
                return;
            }

            DateTime? fin = fila.Table.Columns.Contains("fechaFin") && fila["fechaFin"] != DBNull.Value
                ? (DateTime?)Convert.ToDateTime(fila["fechaFin"])
                : null;
            if (fin.HasValue && fin.Value.Date >= hoy)
            {
                return;
            }

            string nombre = Convert.ToString(fila["nombre"], CultureInfo.CurrentCulture);
            EstadoVigencia estado = VigenciaVista.Evaluar(null, fin, hoy);
            actividad.Intentaron.Add(new SocioPorCobrar
            {
                Id = id,
                Nombre = nombre,
                Iniciales = Iniciales(nombre),
                Subtitulo = fin.HasValue ? estado.Texto.ToLowerInvariant() : "sin membresía",
                Clave = "bad",
                Urgente = true
            });
        }

        private static string DescribirDecision(string decision)
        {
            switch (decision)
            {
                case "Vencido": return "Membresía vencida";
                case "SinPlan": return "Sin plan";
                case "PendienteInicio": return "Plan aún no inicia";
                case "NoEncontrado": return "Socio no encontrado";
                default: return "No admitido";
            }
        }

        private void AplicarActividad(ActividadRecepcion actividad)
        {
            icIntentaron.ItemsSource = actividad.Intentaron;
            icVencenHoy.ItemsSource = actividad.VencenHoy;
            icPorVencer.ItemsSource = actividad.PorVencer;
            txtConteoIntentaron.Text = actividad.Intentaron.Count.ToString(CultureInfo.InvariantCulture);
            txtConteoVencenHoy.Text = actividad.VencenHoy.Count.ToString(CultureInfo.InvariantCulture);
            txtConteoPorVencer.Text = actividad.PorVencer.Count.ToString(CultureInfo.InvariantCulture);
            seccionIntentaron.Visibility = actividad.Intentaron.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            seccionVencenHoy.Visibility = actividad.VencenHoy.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            seccionPorVencer.Visibility = actividad.PorVencer.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            txtSinPorCobrar.Visibility = actividad.Intentaron.Count + actividad.VencenHoy.Count + actividad.PorVencer.Count == 0
                ? Visibility.Visible
                : Visibility.Collapsed;

            icEntradasHoy.ItemsSource = actividad.Eventos;
            txtSinEntradas.Visibility = actividad.Eventos.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        // ---- Búsqueda de socio -----------------------------------------------------------------------------------

        private void txtBuscarSocio_TextChanged(object sender, TextChangedEventArgs e)
        {
            string texto = (txtBuscarSocio.Text ?? string.Empty).Trim();
            if (texto.Length < 2)
            {
                popBusqueda.IsOpen = false;
                return;
            }

            if (_catalogoSocios == null)
            {
                CargarCatalogoSocios();
                return;
            }

            FiltrarBusqueda(texto);
        }

        private void txtBuscarSocio_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
        {
            if (e.Key == System.Windows.Input.Key.Escape)
            {
                txtBuscarSocio.Clear();
                popBusqueda.IsOpen = false;
                e.Handled = true;
            }
        }

        private void CargarCatalogoSocios()
        {
            if (_cargandoCatalogo)
            {
                return;
            }

            _cargandoCatalogo = true;
            Task.Run(() =>
            {
                DataTable dt = new Miembro_Conexion().ObtenerMiembros();
                List<SocioBusqueda> lista = new List<SocioBusqueda>();
                foreach (DataRow fila in dt.Rows)
                {
                    string nombre = Convert.ToString(fila["nombre"], CultureInfo.CurrentCulture) ?? string.Empty;
                    string telefono = dt.Columns.Contains("telefono") && fila["telefono"] != DBNull.Value
                        ? fila["telefono"].ToString()
                        : string.Empty;
                    lista.Add(new SocioBusqueda
                    {
                        Id = Convert.ToInt64(fila["id"], CultureInfo.InvariantCulture),
                        Nombre = nombre,
                        Detalle = (string.IsNullOrWhiteSpace(telefono) ? "Sin teléfono" : telefono) + " · ID " + fila["id"],
                        Texto = (nombre + " " + telefono).ToLowerInvariant()
                    });
                }

                return lista;
            }).ContinueWith(t =>
            {
                if (Dispatcher == null || Dispatcher.HasShutdownStarted)
                {
                    return;
                }

                Dispatcher.BeginInvoke((Action)(() =>
                {
                    _cargandoCatalogo = false;
                    if (!IsLoaded)
                    {
                        return;
                    }

                    if (t.IsFaulted)
                    {
                        Exception error = t.Exception != null ? t.Exception.GetBaseException() : null;
                        MostrarErrorEntrada(error is AutorizacionException
                            ? error.Message
                            : "No se pudo consultar la lista de socios. " + (error != null ? error.Message : string.Empty));
                        return;
                    }

                    _catalogoSocios = t.Result;
                    string texto = (txtBuscarSocio.Text ?? string.Empty).Trim();
                    if (texto.Length >= 2)
                    {
                        FiltrarBusqueda(texto);
                    }
                }));
            });
        }

        private void FiltrarBusqueda(string texto)
        {
            string minusculas = texto.ToLowerInvariant();
            List<SocioBusqueda> resultados = _catalogoSocios.Where(s => s.Texto.Contains(minusculas)).Take(8).ToList();
            lbBusqueda.SelectionChanged -= lbBusqueda_SelectionChanged;
            lbBusqueda.ItemsSource = resultados;
            lbBusqueda.SelectedIndex = -1;
            lbBusqueda.SelectionChanged += lbBusqueda_SelectionChanged;
            popBusqueda.IsOpen = resultados.Count > 0;
        }

        private void lbBusqueda_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            SocioBusqueda elegido = lbBusqueda.SelectedItem as SocioBusqueda;
            if (elegido == null)
            {
                return;
            }

            popBusqueda.IsOpen = false;
            txtBuscarSocio.Clear();
            MostrarSocioConsultado(elegido.Id);
        }

        // Consulta de un socio elegido en la búsqueda: no registra entrada ni audita; solo ofrece cobrar.
        private void MostrarSocioConsultado(long idMiembro)
        {
            Task.Run(() => new Miembro_Conexion().ObtenerUsuarioPorId(idMiembro)).ContinueWith(t =>
            {
                if (Dispatcher == null || Dispatcher.HasShutdownStarted)
                {
                    return;
                }

                Dispatcher.BeginInvoke((Action)(() =>
                {
                    if (!IsLoaded || t.IsFaulted || t.Result == null || t.Result.Rows.Count == 0)
                    {
                        return;
                    }

                    _coordinadorSolicitudes.Iniciar();
                    DataRow fila = t.Result.Rows[0];
                    string nombre = Convert.ToString(fila["nombre"], CultureInfo.CurrentCulture);
                    DateTime? inicio = t.Result.Columns.Contains("fechaInicio") && fila["fechaInicio"] != DBNull.Value
                        ? (DateTime?)Convert.ToDateTime(fila["fechaInicio"]) : null;
                    DateTime? fin = t.Result.Columns.Contains("fechaFin") && fila["fechaFin"] != DBNull.Value
                        ? (DateTime?)Convert.ToDateTime(fila["fechaFin"]) : null;
                    EstadoVigencia estado = VigenciaVista.Evaluar(inicio, fin, DateTime.Today);

                    txtNombre.Text = nombre;
                    txtIniciales.Text = Iniciales(nombre);
                    txtMembresia.Text = "—";
                    txtFechaFin.Text = fin.HasValue ? fin.Value.ToString("dd/MM/yyyy", Mexico) : "—";
                    txtDecision.Text = estado.Etiqueta;
                    txtDecision.SetResourceReference(TextBlock.ForegroundProperty,
                        estado.Clave == "ok" ? "Ok" : estado.Clave == "warn" ? "Warn" : estado.Clave == "bad" ? "Bad" : "Ink2");
                    txtMotivoDecision.Text = estado.Texto;
                    txtAccionDecision.Text = "Consulta: no se registró entrada. Para dejarlo pasar usa su huella o la entrada manual.";
                    txtAsistencia.Text = string.Empty;
                    PintarCabeceraLectura("Socio consultado", "i", "Soft", "Ink2");
                    OcultarAccionesTarjeta();
                    _socioTarjeta = idMiembro;
                    _origenTarjeta = null;
                    btnCobrarRenovacion.Content = "Cobrar membresía";
                    btnCobrarRenovacion.Visibility = Visibility.Visible;
                }));
            });
        }

        // ---- Botones fijos y menú secundario ------------------------------------------------------------------------

        private void MasOpciones_Click(object sender, RoutedEventArgs e)
        {
            panelMasOpciones.Visibility = panelMasOpciones.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;
        }

        private void PaseDia_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                Autorizacion.Exigir(PermisoOperacion.VerVisitas, "Ver y cobrar visitas");
                Window ventana = new Window
                {
                    Title = "Pase de día",
                    Owner = this,
                    Width = 1100,
                    Height = 760,
                    WindowStartupLocation = WindowStartupLocation.CenterOwner,
                    Content = new VisitasView()
                };
                ventana.SetResourceReference(Window.BackgroundProperty, "WindowBg");
                ventana.SetResourceReference(Window.ForegroundProperty, "Ink");
                ventana.ShowDialog();
                RefrescarActividad();
            }
            catch (AutorizacionException ex)
            {
                MessageBox.Show(ex.Message, "Acceso denegado", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }

        private void NuevoSocio_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                Autorizacion.Exigir(PermisoOperacion.AltaSocio, "Registrar nuevo socio");
                using (FormAgregar formAgregar = new FormAgregar())
                {
                    RegistroFormulariosAbiertos.Registrar(formAgregar);
                    formAgregar.ShowDialog();
                }

                _catalogoSocios = null;
                if (SesionOperador.EstaAutenticado)
                {
                    RefrescarActividad();
                }
            }
            catch (AutorizacionException ex)
            {
                MessageBox.Show(ex.Message, "Acceso denegado", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }

        // Salir del modo acceso: MainWindow cierra la sesión y pide el inicio de sesión del operador (LoginWindow en modo desbloqueo).
        private void SalirModoAcceso_Click(object sender, RoutedEventArgs e)
        {
            MainWindow principal = Application.Current != null ? Application.Current.MainWindow as MainWindow : null;
            if (principal != null)
            {
                principal.SalirModoAcceso();
            }
        }
    }
}
