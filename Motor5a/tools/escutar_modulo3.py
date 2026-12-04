#!/usr/bin/env python3
"""
Módulo 3 de teste para o Motor 5a.

Faz o papel do Supervisório só no que interessa para validar o Motor 5a (REQ-5.3, 5.4 e 5.7):
escuta a porta UDP dos alarmes, confere cada datagrama contra os schemas 105/1 e 105/2
(TR-05, seção 3.2), agrupa as cópias pelo id_alarme e confere a rajada de 3 cópias idênticas.
Não precisa instalar nada além do Python 3.

Exemplos:
  python3 tools/escutar_modulo3.py                 # escuta a 333 (no Linux, porta < 1024 pede sudo)
  python3 tools/escutar_modulo3.py --porta 3333    # porta alta, sem sudo (ajuste a IHM do 5a)
  python3 tools/escutar_modulo3.py --json          # imprime o JSON completo de cada alarme
"""
import argparse
import json
import re
import socket
import sys
import time

TS = re.compile(r"^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}Z$")
CAUSA = {0: "Operacao_Normal", 1: "Falta_Energia", 2: "Curto_Circuito", 3: "Oscilacao_Intermitente"}

CAMPOS_105_1 = {"URI": str, "id_alarme": int, "timestamp": str, "codigo_evento": int, "causa_raiz": str,
                "regra_disparada": str, "area_afetada": str, "qtd_pacotes_associados": int, "poligono": (list, type(None))}
CAMPOS_105_2 = {"URI": str, "id_alarme": int, "timestamp": str, "codigo_evento": int, "causa_raiz": str,
                "regra_disparada": str, "id_consumidor": int, "frequencia_quedas": int}


def validar(p):
    """Devolve a lista de problemas do pacote em relação ao schema (vazia = ok)."""
    erros = []
    uri = p.get("URI")
    campos = CAMPOS_105_1 if uri == "105/1" else CAMPOS_105_2 if uri == "105/2" else None
    if campos is None:
        return [f"URI desconhecida: {uri!r}"]
    for nome, tipo in campos.items():
        if nome not in p:
            erros.append(f"falta o campo {nome}")
        elif not isinstance(p[nome], tipo) or isinstance(p[nome], bool):
            erros.append(f"{nome} com tipo errado")
    extras = set(p) - set(campos)
    if extras:
        erros.append(f"campos a mais: {sorted(extras)}")
    if erros:
        return erros

    if not TS.match(p["timestamp"]):
        erros.append("timestamp fora do ISO 8601 UTC")
    if p["causa_raiz"] != CAUSA.get(p["codigo_evento"]):
        erros.append("causa_raiz não corresponde ao codigo_evento")

    if uri == "105/1":
        if p["regra_disparada"] != "REGRA_1_VOLUME":
            erros.append("regra_disparada deveria ser REGRA_1_VOLUME")
        if p["codigo_evento"] not in (0, 1):
            erros.append("105/1 só usa codigo_evento 1 (abertura) ou 0 (restabelecimento)")
        pol = p["poligono"]
        if pol is None:
            if p["codigo_evento"] == 1:
                erros.append("abertura sem polígono")
        else:
            if len(pol) < 3:
                erros.append("polígono com menos de 3 vértices")
            if any(not (isinstance(v, list) and len(v) == 2) for v in pol):
                erros.append("vértice que não é [lat, lon]")
            elif any(not (-90 <= v[0] <= 90 and -180 <= v[1] <= 180) for v in pol):
                erros.append("vértice fora do intervalo de graus decimais")
            elif len(pol) > 1 and pol[0] == pol[-1]:
                erros.append("primeiro vértice repetido no final")
    else:
        if p["regra_disparada"] != "REGRA_2_OSCILACAO":
            erros.append("regra_disparada deveria ser REGRA_2_OSCILACAO")
        if p["codigo_evento"] != 3:
            erros.append("105/2 deveria ter codigo_evento 3")
        if p["frequencia_quedas"] < 1:
            erros.append("frequencia_quedas menor que 1")
    return erros


def main():
    ap = argparse.ArgumentParser(description="Módulo 3 de teste para os alarmes do Motor 5a")
    ap.add_argument("--porta", type=int, default=333)
    ap.add_argument("--json", action="store_true", help="imprime o JSON completo")
    args = ap.parse_args()

    s = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
    try:
        s.bind(("0.0.0.0", args.porta))
    except PermissionError:
        sys.exit(f"Sem permissão para a porta {args.porta}. Use sudo ou --porta 3333 (e a mesma porta na IHM do 5a).")
    s.settimeout(0.5)
    print(f"Escutando alarmes na porta UDP {args.porta}. Ctrl+C para encerrar.\n")

    copias = {}       # id_alarme -> [conteúdo bruto, quantidade, instante da 1ª cópia]
    reportados = set()
    divergentes = 0

    def fechar_rajadas(forcar=False):
        agora = time.time()
        for ida, (bruto, n, t0) in list(copias.items()):
            if ida in reportados or (not forcar and agora - t0 < 1.0):
                continue
            reportados.add(ida)
            estado = "OK" if n == 3 else f"ATENÇÃO: {n} cópia(s)"
            print(f"    rajada do id_alarme {ida}: {n} cópia(s) idêntica(s) [{estado}]")

    try:
        while True:
            try:
                dados, origem = s.recvfrom(65535)
            except socket.timeout:
                fechar_rajadas()
                continue

            texto = dados.decode("utf-8", errors="replace")
            try:
                p = json.loads(texto)
            except ValueError:
                print(f"[{time.strftime('%H:%M:%S')}] datagrama não é JSON: {texto[:80]!r}")
                continue

            ida = p.get("id_alarme")
            if ida in copias:
                if copias[ida][0] != dados:
                    divergentes += 1
                    print(f"    ATENÇÃO: cópia do id_alarme {ida} diferente da primeira")
                copias[ida][1] += 1
                continue  # o Módulo 3 descarta as duplicatas pelo id_alarme
            copias[ida] = [dados, 1, time.time()]

            erros = validar(p)
            if p.get("URI") == "105/1":
                tipo = "ABERTURA" if p.get("codigo_evento") == 1 else "RESTABELECIMENTO"
                pol = p.get("poligono")
                resumo = (f"105/1 {tipo} {p.get('area_afetada')} · {p.get('qtd_pacotes_associados')} casas · "
                          f"{len(pol) if pol else 0} vértices")
            else:
                resumo = (f"105/2 OSCILAÇÃO consumidor {p.get('id_consumidor')} · "
                          f"{p.get('frequencia_quedas')} quedas")
            print(f"[{time.strftime('%H:%M:%S')}] id_alarme {ida} de {origem[0]}: {resumo}  "
                  f"schema: {'OK' if not erros else '; '.join(erros)}")
            if args.json:
                print("    " + texto)
    except KeyboardInterrupt:
        pass
    fechar_rajadas(forcar=True)
    print(f"\n{len(copias)} alarme(s) distinto(s), {divergentes} cópia(s) divergente(s).")


if __name__ == "__main__":
    main()
