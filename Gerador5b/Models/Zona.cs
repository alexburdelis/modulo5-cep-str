using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace Gerador5b.Models;

/// <summary>
/// Macrozona urbana (Tabela 2.3.8 do TR-05): código, centroide e faixa contígua de id_consumidor.
/// Implementa INotifyPropertyChanged porque é editada direto no DataGrid da aba de configuração.
/// </summary>
public sealed class Zona : INotifyPropertyChanged
{
    private string codigo;
    private string nome;
    private double lat;
    private double lon;
    private int idIni;
    private int idFim;

    public Zona(string codigo, string nome, double lat, double lon, int idIni, int idFim)
    {
        this.codigo = codigo;
        this.nome = nome;
        this.lat = lat;
        this.lon = lon;
        this.idIni = idIni;
        this.idFim = idFim;
    }

    public string Codigo
    {
        get => codigo;
        set { if (Mudar(ref codigo, value)) Avisar(nameof(Descricao)); }
    }

    public string Nome
    {
        get => nome;
        set { if (Mudar(ref nome, value)) Avisar(nameof(Descricao)); }
    }

    public double Lat { get => lat; set => Mudar(ref lat, value); }
    public double Lon { get => lon; set => Mudar(ref lon, value); }

    public int IdIni
    {
        get => idIni;
        set { if (Mudar(ref idIni, value)) Avisar(nameof(TotalUnidades)); }
    }

    public int IdFim
    {
        get => idFim;
        set { if (Mudar(ref idFim, value)) Avisar(nameof(TotalUnidades)); }
    }

    /// <summary>U_z: quantidade de unidades consumidoras cadastradas na zona.</summary>
    public int TotalUnidades => Math.Max(0, IdFim - IdIni + 1);

    public string Descricao => $"{Codigo} — {Nome}";

    public bool Contem(int id) => id >= IdIni && id <= IdFim;

    // A thread de envio trabalha sobre uma cópia, assim o operador pode mexer
    // na tabela de zonas sem interferir no lote que já está rodando.
    public Zona Clonar() => new(Codigo, Nome, Lat, Lon, IdIni, IdFim);

    public override string ToString() => Descricao;

    public event PropertyChangedEventHandler? PropertyChanged;

    private bool Mudar<T>(ref T campo, T valor, [CallerMemberName] string? prop = null)
    {
        if (EqualityComparer<T>.Default.Equals(campo, valor)) return false;
        campo = valor;
        Avisar(prop);
        return true;
    }

    private void Avisar(string? prop) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(prop));
}
