using System;
using System.Collections.Generic;
using System.Configuration;
using System.Data;
using System.Data.SqlClient;
using System.Globalization;

namespace Gym_System.Core
{
    /// <summary>Intento de entrada rechazado, leído de dbo.AuditoriaOperaciones (resultado DENEGADO).</summary>
    public sealed class IntentoAccesoDenegado
    {
        /// <summary>Socio al que se refiere el intento; null si el detalle de la auditoría no lo identifica.</summary>
        public long? IdMiembro { get; set; }

        /// <summary>Hora local (de este equipo) en la que se auditó el rechazo.</summary>
        public DateTime Fecha { get; set; }

        /// <summary>Decisión de acceso registrada (p. ej. Vencido, SinPlan), tal como la guarda la auditoría.</summary>
        public string Decision { get; set; }
    }

    /// <summary>Entrada del día leída de dbo.Asistencias.</summary>
    public sealed class EntradaAsistenciaDia
    {
        public long Id { get; set; }
        public long? IdMiembro { get; set; }
        public string Nombre { get; set; }
        public DateTime FechaHora { get; set; }
        public string Origen { get; set; }
        public bool RequiereRevision { get; set; }
    }

    /// <summary>
    /// Consultas de solo lectura para la pantalla de recepción: rechazos del día (auditoría) y entradas del día.
    /// Exige el mismo permiso que el resto del acceso (<see cref="PermisoOperacion.OperarAcceso"/>).
    /// Nota: la auditoría solo guarda los rechazos de entrada manual; los rechazos por huella no se persisten.
    /// </summary>
    public sealed class ConsultaActividadAcceso
    {
        private const string PrefijoSocio = "SocioId=";
        private const string PrefijoDecision = "Decision=";

        private readonly string connectionString;

        public ConsultaActividadAcceso()
        {
            ConnectionStringSettings settings = ConfigurationManager.ConnectionStrings["GymDbConnection"];
            if (settings == null || string.IsNullOrWhiteSpace(settings.ConnectionString))
            {
                throw new InvalidOperationException("No se encontró la cadena de conexión 'GymDbConnection' en la configuración.");
            }

            ValidadorConexionSql.ExigirCifradoSiEsRed(settings.ConnectionString);
            connectionString = settings.ConnectionString;
        }

        /// <summary>Rechazos del día de <paramref name="dia"/> (hora local de este equipo), más recientes primero.</summary>
        public List<IntentoAccesoDenegado> ObtenerIntentosDenegados(DateTime dia, int maximo)
        {
            Autorizacion.Exigir(PermisoOperacion.OperarAcceso, "Consultar intentos de entrada rechazados del día");

            DateTime inicioLocal = dia.Date;
            DateTime desdeUtc = inicioLocal.ToUniversalTime();
            DateTime hastaUtc = inicioLocal.AddDays(1).ToUniversalTime();
            List<IntentoAccesoDenegado> lista = new List<IntentoAccesoDenegado>();

            using (SqlConnection conn = new SqlConnection(connectionString))
            {
                conn.Open();
                const string query = @"
                    SELECT TOP (@Maximo) fechaUtc, detalle
                    FROM dbo.AuditoriaOperaciones
                    WHERE categoria = @Categoria
                      AND operacion = @Operacion
                      AND resultado = @Resultado
                      AND fechaUtc >= @Desde AND fechaUtc < @Hasta
                    ORDER BY fechaUtc DESC, id DESC";

                using (SqlCommand cmd = new SqlCommand(query, conn))
                {
                    cmd.Parameters.Add("@Maximo", SqlDbType.Int).Value = maximo;
                    cmd.Parameters.Add("@Categoria", SqlDbType.NVarChar, 30).Value = CategoriaAuditoria.Acceso;
                    cmd.Parameters.Add("@Operacion", SqlDbType.NVarChar, 60).Value = OperacionAuditoria.AsistenciaManual;
                    cmd.Parameters.Add("@Resultado", SqlDbType.NVarChar, 20).Value = ResultadoAuditoria.Denegado;
                    cmd.Parameters.Add("@Desde", SqlDbType.DateTime2).Value = desdeUtc;
                    cmd.Parameters.Add("@Hasta", SqlDbType.DateTime2).Value = hastaUtc;

                    using (SqlDataReader reader = cmd.ExecuteReader())
                    {
                        while (reader.Read())
                        {
                            string detalle = reader.IsDBNull(1) ? null : reader.GetString(1);
                            lista.Add(new IntentoAccesoDenegado
                            {
                                Fecha = DateTime.SpecifyKind(reader.GetDateTime(0), DateTimeKind.Utc).ToLocalTime(),
                                IdMiembro = LeerValorNumerico(detalle, PrefijoSocio),
                                Decision = LeerValorTexto(detalle, PrefijoDecision)
                            });
                        }
                    }
                }
            }

            return lista;
        }

        /// <summary>Entradas registradas el día de <paramref name="dia"/> (FechaHora del gimnasio), más recientes primero.</summary>
        public List<EntradaAsistenciaDia> ObtenerEntradasDelDia(DateTime dia, int maximo)
        {
            Autorizacion.Exigir(PermisoOperacion.OperarAcceso, "Consultar entradas del día");

            DateTime desde = dia.Date;
            DateTime hastaExclusivo = desde.AddDays(1);
            List<EntradaAsistenciaDia> lista = new List<EntradaAsistenciaDia>();

            using (SqlConnection conn = new SqlConnection(connectionString))
            {
                conn.Open();
                const string query = @"
                    SELECT TOP (@Maximo) id, IdMiembro, FechaHora, Origen, NombreSocioHistorico, RequiereRevision
                    FROM dbo.Asistencias
                    WHERE FechaHora >= @Desde AND FechaHora < @HastaExclusivo
                    ORDER BY FechaHora DESC, id DESC";

                using (SqlCommand cmd = new SqlCommand(query, conn))
                {
                    cmd.Parameters.Add("@Maximo", SqlDbType.Int).Value = maximo;
                    cmd.Parameters.Add("@Desde", SqlDbType.DateTime2).Value = desde;
                    cmd.Parameters.Add("@HastaExclusivo", SqlDbType.DateTime2).Value = hastaExclusivo;

                    using (SqlDataReader reader = cmd.ExecuteReader())
                    {
                        while (reader.Read())
                        {
                            lista.Add(new EntradaAsistenciaDia
                            {
                                Id = reader.GetInt64(0),
                                IdMiembro = reader.IsDBNull(1) ? (long?)null : reader.GetInt64(1),
                                FechaHora = reader.GetDateTime(2),
                                Origen = reader.GetString(3),
                                Nombre = reader.GetString(4),
                                RequiereRevision = reader.GetBoolean(5)
                            });
                        }
                    }
                }
            }

            return lista;
        }

        // El detalle de la auditoría tiene la forma "SocioId=12; Decision=Vencido; Resultado=NO_ADMITIDO".
        internal static long? LeerValorNumerico(string detalle, string prefijo)
        {
            string texto = LeerValorTexto(detalle, prefijo);
            long valor;
            return long.TryParse(texto, NumberStyles.Integer, CultureInfo.InvariantCulture, out valor) ? valor : (long?)null;
        }

        internal static string LeerValorTexto(string detalle, string prefijo)
        {
            if (string.IsNullOrEmpty(detalle))
            {
                return null;
            }

            foreach (string parte in detalle.Split(';'))
            {
                string limpio = parte.Trim();
                if (limpio.StartsWith(prefijo, StringComparison.Ordinal))
                {
                    return limpio.Substring(prefijo.Length).Trim();
                }
            }

            return null;
        }
    }
}
