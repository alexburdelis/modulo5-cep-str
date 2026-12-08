#!/usr/bin/env python3
"""
Receptor de validação para o Gerador 5b.

Faz o papel do Motor 5a só no que interessa para testar o gerador: escuta a porta UDP,
confere cada datagrama contra o contrato da URI 105/0 (TR-05, seção 3.1) e imprime um
resumo no fim. Não precisa instalar nada além do Python 3.

Exemplos:
  python3 tools/validar_udp.py                         # escuta a 5005 até Ctrl+C
  python3 tools/validar_udp.py --esperado 1000         # para sozinho ao chegar em 1000
  python3 tools/validar_udp.py --mostrar 5             # imprime os 5 primeiros JSON crus
  python3 tools/validar_udp.py --id 4502               # sequência de códigos do consumidor 4502
  python3 tools/validar_udp.py --so-contar             # só conta (para 50 mil pacotes/s)
"""
import argparse
import collections
import json
import os
import re
import socket
import sys
import time

CAMPOS = {
    "URI": str, "id_consumidor": int, "codigo_zona": str, "codigo_evento": int,
    "latitude": float, "longitude": float, "timestamp": str,
}
TS = re.compile(r"^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}Z$")


def carregar_zonas(caminho):
    """Lê as zonas do config.json do gerador: {codigo: (lat, lon, id_ini, id_fim)}."""
    padrao = {
        "ZONA_CENTRO": (-18.9186, -48.2772, 1, 50000),
        "ZONA_SUDOESTE": (-18.9350, -48.2950, 50001, 100000),
        "ZONA_LESTE": (-18.9050, -48.2500, 100001, 150000),
        "ZONA_NORTE": (-18.9000, -48.2800, 150001, 200000),
        "ZONA_SUL": (-18.9500, -48.2700, 200001, 250000),
        "ZONA_OESTE": (-18.9200, -48.3100, 250001, 300000),
    }
    try:
        with open(caminho, encoding="utf-8") as f:
            lista = json.load(f)["gerador"]["zonas"]
        return {z["codigo"]: (z["lat"], z["lon"], z["id_ini"], z["id_fim"]) for z in lista}, caminho
    except (OSError, KeyError, ValueError):
        return padrao, "valores nominais do TR-05 (config.json não lido)"


def main():
    aqui = os.path.dirname(os.path.abspath(__file__))
    ap = argparse.ArgumentParser(description="Receptor de validação do Gerador 5b")
    ap.add_argument("--porta", type=int, default=5005)
    ap.add_argument("--config", default=os.path.join(aqui, "..", "config.json"))
    ap.add_argument("--jitter", type=float, default=0.002, help="amplitude Δ esperada (graus)")
    ap.add_argument("--esperado", type=int, default=0, help="para ao receber N pacotes")
    ap.add_argument("--ociosidade", type=float, default=3.0,
                    help="encerra após N s sem pacotes (depois do primeiro); 0 = só Ctrl+C")
    ap.add_argument("--mostrar", type=int, default=0, help="imprime os N primeiros datagramas")
    ap.add_argument("--id", type=int, action="append", default=[],
                    help="acompanha a sequência de codigo_evento deste id_consumidor")
    ap.add_argument("--so-contar", action="store_true", help="não interpreta o JSON, só conta")
    a = ap.parse_args()

    zonas, origem = carregar_zonas(a.config)

    sock = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
    sock.setsockopt(socket.SOL_SOCKET, socket.SO_RCVBUF, 8 * 1024 * 1024)
    sock.bind(("0.0.0.0", a.porta))
    sock.settimeout(0.5)
    print(f"Escutando UDP/{a.porta}  (zonas: {origem})")
    print("Inicie o envio no Gerador 5b. Ctrl+C encerra e mostra o resumo.\n")

    n = 0
    bytes_min, bytes_max = 10**9, 0
    t_ini = t_fim = None
    por_segundo = collections.Counter()
    problemas = collections.Counter()
    exemplos = {}
    por_codigo = collections.Counter()
    por_zona = collections.Counter()
    ids = set()
    desvio = {}  # codigo_evento -> [max|dlat|, max|dlon|, n fora de ±jitter]
    faixa_ids = {}  # codigo_zona -> [min, max]
    seqs = {i: [] for i in a.id}

    def falha(tipo, detalhe):
        problemas[tipo] += 1
        exemplos.setdefault(tipo, detalhe)

    try:
        while True:
            try:
                dados, _ = sock.recvfrom(65535)
            except socket.timeout:
                if t_fim is not None and a.ociosidade > 0 and time.perf_counter() - t_fim > a.ociosidade:
                    break
                continue

            agora = time.perf_counter()
            if t_ini is None:
                t_ini = agora
            t_fim = agora
            n += 1
            por_segundo[int(agora - t_ini)] += 1
            bytes_min = min(bytes_min, len(dados))
            bytes_max = max(bytes_max, len(dados))

            if a.mostrar and n <= a.mostrar:
                print(f"#{n:<4} {dados.decode('utf-8', 'replace')}")

            if not a.so_contar:
                try:
                    p = json.loads(dados.decode("utf-8"))
                except (UnicodeDecodeError, ValueError):
                    falha("JSON inválido / não UTF-8", dados[:80])
                    p = None

                if p is not None:
                    ok = True
                    for campo, tipo in CAMPOS.items():
                        v = p.get(campo)
                        if v is None or isinstance(v, bool) or not (
                                isinstance(v, tipo) or (tipo is float and isinstance(v, int))):
                            falha(f"campo ausente ou com tipo errado: {campo}", p)
                            ok = False
                    if ok:
                        if p["URI"] != "105/0":
                            falha("URI diferente de 105/0", p)
                        if not TS.match(p["timestamp"]):
                            falha("timestamp fora do formato ISO 8601 UTC", p)
                        if p["codigo_evento"] not in (0, 1, 2, 3):
                            falha("codigo_evento fora de 0..3", p)

                        cod, zid = p["codigo_evento"], p["id_consumidor"]
                        por_codigo[cod] += 1
                        por_zona[p["codigo_zona"]] += 1
                        ids.add(zid)

                        if zid in seqs:
                            seqs[zid].append((agora - t_ini, cod))

                        z = zonas.get(p["codigo_zona"])
                        if z is None:
                            falha("codigo_zona desconhecido", p)
                        else:
                            lat0, lon0, i0, i1 = z
                            if not i0 <= zid <= i1:
                                falha("id_consumidor fora da faixa da zona", p)
                            f = faixa_ids.setdefault(p["codigo_zona"], [zid, zid])
                            f[0], f[1] = min(f[0], zid), max(f[1], zid)
                            d = desvio.setdefault(cod, [0.0, 0.0, 0])
                            dlat, dlon = abs(p["latitude"] - lat0), abs(p["longitude"] - lon0)
                            d[0], d[1] = max(d[0], dlat), max(d[1], dlon)
                            if dlat > a.jitter + 1e-6 or dlon > a.jitter + 1e-6:
                                d[2] += 1

            if a.esperado and n >= a.esperado:
                break
    except KeyboardInterrupt:
        pass

    # ---------------------------------------------------------------- resumo
    print("\n" + "=" * 64)
    print("RESUMO DA CAPTURA")
    print("=" * 64)
    if n == 0:
        print("Nenhum datagrama recebido. Confira IP/porta no gerador e o firewall.")
        return
    dur = (t_fim - t_ini) if t_fim > t_ini else 1e-9
    print(f"Datagramas recebidos : {n:,}".replace(",", "."))
    print(f"Duração da captura   : {dur:.2f} s")
    print(f"Taxa média           : {(n - 1) / dur:,.0f} pacotes/s".replace(",", "."))
    if por_segundo:
        pico = max(por_segundo.values())
        print(f"Pico em 1 s          : {pico:,} pacotes".replace(",", "."))
    print(f"Tamanho do datagrama : {bytes_min} a {bytes_max} bytes")
    if a.esperado:
        print(f"Esperado             : {a.esperado:,} -> {'OK' if n == a.esperado else 'DIFERENTE'}".replace(",", "."))

    if not a.so_contar:
        print(f"IDs distintos        : {len(ids):,}".replace(",", "."))
        print("\nPor codigo_evento:")
        nomes = {0: "Operação normal", 1: "Falta de energia", 2: "Curto-circuito", 3: "Oscilação"}
        for c in sorted(por_codigo):
            print(f"  {c} ({nomes[c]:<16}): {por_codigo[c]:>9,}".replace(",", "."))
        print("\nPor zona (e faixa de IDs vista):")
        for zc in sorted(por_zona):
            f = faixa_ids.get(zc, ["-", "-"])
            print(f"  {zc:<14}: {por_zona[zc]:>9,}   ids {f[0]} a {f[1]}".replace(",", "."))
        print(f"\nDesvio das coordenadas em relação ao centroide (esperado ≤ ±{a.jitter}):")
        for c in sorted(desvio):
            d = desvio[c]
            print(f"  código {c}: máx |Δlat|={d[0]:.5f}  máx |Δlon|={d[1]:.5f}  "
                  f"pacotes fora de ±{a.jitter}: {d[2]}")
        print("  (a zona selecionada pode ter centro editado na tela; nesse caso compare com ele)")

        for i, seq in seqs.items():
            print(f"\nSequência do consumidor {i}:")
            if not seq:
                print("  nenhum pacote visto")
            for t, c in seq[:40]:
                print(f"  t={t:8.2f} s  codigo_evento={c}")
            if len(seq) > 40:
                print(f"  ... (+{len(seq) - 40} pacotes)")

        print("\nProblemas de contrato:")
        if not problemas:
            print("  nenhum  ✓")
        for tipo, q in problemas.items():
            print(f"  ✗ {tipo}: {q}x  (exemplo: {exemplos[tipo]})")


if __name__ == "__main__":
    sys.exit(main())
