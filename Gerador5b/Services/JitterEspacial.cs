namespace Gerador5b.Services;

/// <summary>
/// Equações 2 e 3 do TR-05: coordenada = centro + U(-Δ, +Δ), sorteada de forma
/// independente em cada eixo.
/// </summary>
public static class JitterEspacial
{
    // Diferente do mockup da prática, aqui o sorteio é em double desde o início
    // (lá o rnd.Next(-10,10)/5000 era divisão inteira e sempre dava zero).
    public static double Aplicar(double centro, double amplitude, Random rnd) =>
        centro + (rnd.NextDouble() * 2.0 - 1.0) * amplitude;
}
