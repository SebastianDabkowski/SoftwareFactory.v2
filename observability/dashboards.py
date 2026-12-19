"""Generate the provisioned Grafana dashboards. No API credentials required."""

import argparse
import json
import os
from pathlib import Path
from textwrap import dedent


SOURCE = {"type": "postgres", "uid": "sf-postgres"}
BASE = os.environ.get("GRAFANA_PATH", "/api/grafana/").rstrip("/")
HOME = BASE + "/d/sf-overview/fabryka-centrum-operacyjne"
TRACES = BASE + "/d/sf-traces/fabryka-przebiegi-zadan"
HTTP = BASE + "/d/sf-http/fabryka-http-i-wyjatki"
PROJECT = "project IN (${project:sqlstring})"
WINDOW = "$__timeFilter(at) AND " + PROJECT
BUCKET = "date_bin('5 minutes', at, TIMESTAMPTZ '2000-01-01 00:00:00+00')"
P95 = "percentile_cont(0.95) WITHIN GROUP (ORDER BY duration_ms)"
FAIL = "result IN ('error','blocked','interrupted')"
AGENT = "CASE agent WHEN 'frontenddeveloper' THEN 'Frontend Dev' WHEN 'qa' THEN 'QA' " \
        "WHEN 'designsystem' THEN 'Design System' " \
        "WHEN 'ba' THEN 'BA' WHEN 'codequality' THEN 'Code Quality' WHEN 'selffix' THEN 'Self Fix' " \
        "WHEN 'loganalyst' THEN 'Log Analyst' ELSE initcap(coalesce(agent, 'system')) END"
KIND = """CASE kind WHEN 'agent' THEN 'Agent' WHEN 'verification' THEN 'Weryfikacja'
    WHEN 'task' THEN 'Zadanie' WHEN 'sprint' THEN 'Sprint' WHEN 'deployment' THEN 'Wdrożenie'
    WHEN 'preview' THEN 'Podgląd QA' WHEN 'self_fix' THEN 'Self Fix' WHEN 'run' THEN 'Przebieg' END"""
RESULTS = {"ok": ("OK", "green"), "error": ("Błąd", "red"), "blocked": ("Blokada", "orange"),
           "rework": ("Do poprawy", "yellow"), "interrupted": ("Przerwano", "purple")}
STATES = {"completed": ("Ukończony", "green"), "running": ("W toku", "blue"),
          "blocked": ("Blokada", "red"), "planned": ("Zaplanowany", "purple"),
          "created": ("Utworzony", "blue"), "stale": ("Brak odczytu", "orange")}
HEALTH = {"0": ("Brak odpowiedzi", "red"), "1": ("Działa", "green")}
PROJECT_LINK = TRACES + '?from=${__from}&to=${__to}&var-project=${__data.fields["Projekt"]}'
TASK_LINK = PROJECT_LINK + '&var-sprint=${__data.fields["Sprint"]}&var-task=${__data.fields["Zadanie"]}'
TRACE_LINK = PROJECT_LINK + '&var-trace=${__value.raw}'


def selector(name, label, query):
    return {"name": name, "label": label, "type": "query", "datasource": SOURCE, "query": query,
            "refresh": 1, "multi": True, "includeAll": True, "sort": 1, "options": [],
            "current": {"text": "All", "value": "$__all"}}


def dashboard(uid, title):
    pages = [("sf-overview", "Centrum operacyjne", HOME), ("sf-traces", "Przebiegi zadań", TRACES),
             ("sf-http", "HTTP i wyjątki", HTTP)]
    # Factory and other proxy-only traffic don't have corresponding sprint projects.
    params = "" if uid == "sf-http" else "?${project:queryparam}"
    return {"uid": uid, "title": title, "schemaVersion": 39, "version": 1, "editable": False,
            "tags": ["Software Factory"], "timezone": "Europe/Warsaw", "refresh": "30s",
            "time": {"from": "now-24h", "to": "now"},
            "timepicker": {"refresh_intervals": ["30s", "1m", "5m", "15m"]},
            "links": [{"type": "link", "title": name, "url": url + params,
                       "keepTime": True, "includeVars": False, "targetBlank": False}
                      for page, name, url in pages if page != uid],
            "templating": {"list": [selector("project", "Projekt", "SELECT DISTINCT project FROM sf_projects")]},
            "panels": []}


def mapping(values):
    return [{"type": "value", "options": {k: {"text": txt, "color": color}
                                          for k, (txt, color) in values.items()}}]


def thresholds(base, *limits):
    return {"mode": "absolute", "steps": [{"value": v, "color": c} for v, c in [(None, base), *limits]]}


def field(name, **options):
    return {"matcher": {"id": "byName", "options": name},
            "properties": [{"id": k.replace("__", "."), "value": v} for k, v in options.items()]}


def link(name, url, title):
    return field(name, links=[{"title": title, "url": url, "targetBlank": False}])


def mapped(name, values):
    return field(name, mappings=mapping(values), custom__cellOptions={"type": "color-text"})


def panel(view, kind, title, rect, sql, description, options, overrides=(), **defaults):
    view["panels"].append({
        "id": len(view["panels"]) + 1, "type": kind, "title": title, "description": description,
        "gridPos": dict(zip(("x", "y", "w", "h"), rect)), "datasource": SOURCE,
        "targets": [{"refId": "A", "datasource": SOURCE, "rawQuery": True, "editorMode": "code",
                     "format": "time_series" if kind == "timeseries" else "table",
                     "rawSql": dedent(sql).strip()}],
        "fieldConfig": {"defaults": {"noValue": "—", **defaults}, "overrides": list(overrides)},
        "options": options,
    })


def stat(view, title, rect, sql, description, unit="short", scale=None, values=None, digits=0):
    panel(view, "stat", title, rect, sql, description, {
        "reduceOptions": {"values": False, "calcs": ["last"], "fields": ""},
        "colorMode": "value", "graphMode": "none", "textMode": "value", "justifyMode": "center",
    }, unit=unit, decimals=digits, color={"mode": "thresholds"},
          thresholds=scale or thresholds("blue"), mappings=mapping(values) if values else [])


def chart(view, title, rect, sql, description, unit, colors, bars=False):
    overrides = [field(label, color={"mode": "fixed", "fixedColor": color})
                 for label, color in colors.items()]
    panel(view, "timeseries", title, rect, sql, description, {
        "legend": {"displayMode": "list", "placement": "bottom", "showLegend": True},
        "tooltip": {"mode": "multi", "sort": "desc"},
    }, overrides, unit=unit, min=0, custom={
        "drawStyle": "bars" if bars else "line", "lineWidth": 1 if bars else 2,
        "fillOpacity": 82 if bars else 12, "spanNulls": False, "showPoints": "auto",
        "stacking": {"mode": "normal" if bars else "none", "group": "A"},
    })


def table(view, title, rect, sql, description, *overrides):
    panel(view, "table", title, rect, sql, description, {"showHeader": True, "cellHeight": "sm"},
          overrides, custom={"align": "auto", "cellOptions": {"type": "auto"}})


def event_table(view, rect, condition, detailed):
    columns = ', run_id AS "Przebieg", invocation AS "Wywołanie"' if detailed else ""
    table(view, "Dziennik zdarzeń" if detailed else "Ostatnie problemy", rect, f"""
        SELECT at AS "Czas", project AS "Projekt", coalesce(sprint, '-') AS "Sprint",
               coalesce(task, '-') AS "Zadanie", attempt AS "Próba", {KIND} AS "Etap",
               {AGENT} AS "Rola", result AS "Wynik", duration_ms AS "Czas trwania",
               reason AS "Szczegóły"{columns}
        FROM sf_steps WHERE {condition}
        ORDER BY at DESC, id LIMIT {300 if detailed else 80}
    """, ("Ostatnie 300 zdarzeń. Kliknij ID przebiegu lub wywołania, aby zobaczyć jego zdarzenia. "
          "Czas trwania jest dostępny dla sparowanych zdarzeń początku i końca." if detailed else
          "Ostatnie 80 zdarzeń wymagających uwagi. Kliknij zadanie, aby przejrzeć jego próby. "
          "Kilka zdarzeń może dotyczyć tego samego problemu."),
          field("Czas", unit="time:DD.MM HH:mm:ss", custom__width=145),
          field("Próba", custom__width=65), field("Czas trwania", unit="ms"),
          field("Szczegóły", custom__width=285), mapped("Wynik", RESULTS),
          link("Projekt", PROJECT_LINK, "Otwórz projekt w Grafanie"),
          link("Zadanie", TASK_LINK, "Pokaż przebieg zadania"),
          link("Przebieg", TRACE_LINK, "Filtruj według przebiegu"),
          link("Wywołanie", TRACE_LINK, "Filtruj według wywołania"))


def overview():
    view = dashboard("sf-overview", "Fabryka · Centrum operacyjne")
    calls = f"FROM sf_steps WHERE {WINDOW} AND kind = 'agent'"
    current = f"""SELECT DISTINCT ON (project) * FROM sf_projects
                  WHERE {PROJECT} ORDER BY project, at DESC"""
    fresh = "source_ok AND at > now() - interval '3 minutes'"
    stat(view, "Wiek odczytu VPS", (0, 0, 4, 4),
         "SELECT extract(epoch FROM now() - max(at))::float8 FROM sf_host",
         "Czas od ostatniego zapisu kolektora. Ostrzeżenie po 90 s, alarm po 3 min.",
         "s", thresholds("green", (90, "orange"), (180, "red")))
    stat(view, "Blokady projektów", (4, 0, 4, 4),
         f"SELECT sum((state = 'blocked')::int) FROM ({current}) p WHERE {fresh}",
         "Projekty z aktualnym odczytem w stanie blokady.", scale=thresholds("green", (1, "orange")))
    stat(view, "Zadania w toku", (8, 0, 4, 4),
         f"SELECT sum(tasks_running) FROM ({current}) p WHERE {fresh}",
         "Ostatni poprawny stan, maksymalnie sprzed 3 minut.")
    stat(view, "Wywołania agentów", (12, 0, 4, 4), "SELECT count(*) " + calls,
         "Zakończone wywołania w wybranym okresie.")
    stat(view, "Odsetek błędów", (16, 0, 4, 4),
         f"SELECT 100.0 * count(*) FILTER (WHERE {FAIL}) / nullif(count(*), 0) {calls}",
         "Błędy, blokady i przerwania wśród zakończonych wywołań agentów. Odrzucenie kodu to osobny wynik.",
         "percent", thresholds("green", (1, "orange"), (5, "red")), digits=1)
    stat(view, "P95 wywołań", (20, 0, 4, 4), f"SELECT {P95} {calls}",
         "95% zmierzonych wywołań trwało co najwyżej tyle czasu.", "ms", digits=1)
    chart(view, "Wywołania agentów · co 5 min", (0, 4, 14, 8), f"""
        SELECT {BUCKET} AS "time", count(*) FILTER (WHERE result = 'ok') AS "OK",
          count(*) FILTER (WHERE result = 'rework') AS "Do poprawy",
          count(*) FILTER (WHERE {FAIL}) AS "Błędy i blokady"
        {calls} GROUP BY 1 ORDER BY 1
    """, "Wyniki według czasu zakończenia.", "short",
          {"OK": "blue", "Do poprawy": "orange", "Błędy i blokady": "red"}, bars=True)
    chart(view, "Czas pracy agentów · co 5 min", (14, 4, 10, 8), f"""
        SELECT {BUCKET} AS "time", percentile_cont(0.5) WITHIN GROUP (ORDER BY duration_ms) AS "Mediana",
          {P95} AS "P95" {calls} AND duration_ms IS NOT NULL GROUP BY 1 ORDER BY 1
    """, "Mediana i 95. percentyl czasu pojedynczego wywołania.", "ms", {"Mediana": "blue", "P95": "purple"})
    table(view, "Projekty · stan bieżący", (0, 12, 24, 8), f"""
        SELECT project AS "Projekt", CASE WHEN {fresh} THEN state ELSE 'stale' END AS "Stan",
          sprint AS "Sprint", tasks_done AS "Gotowe", tasks_total AS "Wszystkie", tasks_running AS "W toku",
          bugs_open AS "Otwarte błędy", at AS "Odczyt"
        FROM ({current}) p ORDER BY ({fresh}), (state = 'blocked') DESC, project
    """, "Kliknij projekt, aby zobaczyć jego przebiegi. Odczyty starsze niż 3 minuty są oznaczone jako nieaktualne.",
          mapped("Stan", STATES), field("Odczyt", unit="time:DD.MM HH:mm:ss"),
          link("Projekt", PROJECT_LINK, "Pokaż przebiegi projektu"))
    event_table(view, (0, 20, 24, 10), WINDOW + " AND result <> 'ok'", False)
    table(view, "Zasoby i koszty według projektu", (0, 30, 12, 8), f"""
        SELECT project AS "Projekt", sum(tokens) / 1000000.0 AS "Tokeny (mln)",
          sum(cost_usd) AS "Koszt", count(cost_usd) AS "Wycenione", count(*) AS "Wpisy"
        FROM sf_usage WHERE {WINDOW} GROUP BY project ORDER BY sum(tokens) DESC NULLS LAST
    """, "Suma dostępnych wycen Pi w wybranym okresie. Brak ceny wpisu pomniejsza zakres wyceny.",
          field("Tokeny (mln)", decimals=3), field("Koszt", unit="currencyUSD", decimals=3),
          link("Projekt", PROJECT_LINK, "Otwórz przebiegi projektu"))
    chart(view, "Zużycie tokenów · co 5 min", (12, 30, 12, 8), f"""
        SELECT {BUCKET} AS "time", sum(tokens) AS "Tokeny" FROM sf_usage
        WHERE {WINDOW} GROUP BY 1 ORDER BY 1
    """, "Wszystkie dostępne pomiary Pi dla wybranych projektów.", "short", {"Tokeny": "purple"}, bars=True)
    host = "FROM sf_host WHERE at > now() - interval '3 minutes' ORDER BY at DESC LIMIT 1"
    for x, label, col in [(0, "Panel", "panel_up"), (4, "Router aplikacji", "router_up")]:
        stat(view, label, (x, 38, 4, 4), f"SELECT {col}::int {host}",
             "Ostatnia lokalna próba HTTP na VPS. Brak pomiaru po 3 minutach ciszy.", values=HEALTH)
    stat(view, "Wolny dysk", (8, 38, 4, 4), "SELECT available_gb " + host,
         "Wolna przestrzeń na dysku projektów.", "decgbytes", thresholds("red", (5, "orange"), (10, "green")), digits=1)
    stat(view, "Obciążenie · 1 min", (12, 38, 4, 4), "SELECT load1 " + host,
         "Średnie obciążenie systemu Linux z ostatniej minuty.", digits=2)
    stat(view, "Błędy odczytu", (16, 38, 4, 4), "SELECT read_errors " + host,
         "Błędy odczytu źródeł podczas ostatniego pomiaru.", scale=thresholds("green", (1, "red")))
    stat(view, "Self Fix", (20, 38, 4, 4), "SELECT self_fix " + host,
         "Faza usługi dla całej fabryki.", unit="string",
         values={"waiting": ("Czeka", "blue"), "checking": ("Sprawdza", "blue"),
                 "repairing": ("Naprawia", "orange"), "blocked": ("Blokada", "red"),
                 "diagnosing": ("Diagnozuje", "orange"), "verifying": ("Sprawdza", "orange"),
                 "deploying": ("Wdraża", "orange"), "resuming": ("Wznawia", "orange")})
    chart(view, "VPS · wykorzystanie zasobów", (0, 42, 12, 8), """
        SELECT at AS "time", cpu AS "CPU", ram AS "RAM", disk AS "Dysk"
        FROM sf_host WHERE $__timeFilter(at) ORDER BY at
    """, "Cały serwer, niezależnie od filtra projektów.", "percent",
          {"CPU": "blue", "RAM": "purple", "Dysk": "orange"})
    chart(view, "Lokalne próby HTTP · czas odpowiedzi", (12, 42, 12, 8), """
        SELECT at AS "time", panel_ms AS "Panel", router_ms AS "Router"
        FROM sf_host WHERE $__timeFilter(at) ORDER BY at
    """, "Czas sprawdzania panelu i routera z VPS, w tym prób nieudanych.", "ms",
          {"Panel": "blue", "Router": "green"})
    chart(view, "Dostępność usług · co 5 min", (0, 50, 24, 7), f"""
        SELECT {BUCKET} AS "time", 100.0 * avg(panel_up::int) AS "Panel",
          100.0 * avg(router_up::int) AS "Router" FROM sf_host WHERE $__timeFilter(at) GROUP BY 1 ORDER BY 1
    """, "Udział udanych lokalnych prób HTTP wśród wykonanych pomiarów. Brak prób nie oznacza dostępności.",
          "percent", {"Panel": "blue", "Router": "green"})
    return view


def traces():
    view = dashboard("sf-traces", "Fabryka · Przebiegi zadań")
    scope = PROJECT + " AND coalesce(sprint, '-') IN (${sprint:sqlstring})"
    view["templating"]["list"].extend([
        selector("sprint", "Sprint", f"SELECT DISTINCT coalesce(sprint,'-') FROM sf_steps WHERE {PROJECT} UNION SELECT '-'"),
        selector("task", "Zadanie", f"SELECT DISTINCT coalesce(task,'-') FROM sf_steps WHERE {scope} UNION SELECT '-'"),
        selector("agent", "Rola", "SELECT DISTINCT coalesce(agent, 'system') FROM sf_steps UNION SELECT 'system'"),
        selector("result", "Wynik", "SELECT label AS __text, code AS __value FROM (VALUES " +
                 ", ".join(f"('{v[0]}','{k}')" for k, v in RESULTS.items()) + ") AS results(label, code)"),
        {"name": "trace", "type": "textbox", "label": "ID przebiegu lub wywołania",
         "query": "", "current": {"text": "", "value": ""}, "options": []},
    ])
    condition = """$__timeFilter(at) AND """ + scope + """
        AND coalesce(task, '-') IN (${task:sqlstring}) AND coalesce(agent, 'system') IN (${agent:sqlstring})
        AND result IN (${result:sqlstring})
        AND (trim(${trace:sqlstring}) = '' OR trim(${trace:sqlstring}) IN (run_id, invocation))"""
    steps = "FROM sf_steps WHERE " + condition
    for x, label, match, color in [(0, "Zdarzenia", "true", "blue"), (6, "Udane", "result = 'ok'", "green"),
                                    (12, "Do poprawy", "result = 'rework'", "orange"), (18, "Błędy i blokady", FAIL, "red")]:
        stat(view, label, (x, 0, 6, 4), f"SELECT count(*) {steps} AND {match}",
             "Liczba zdarzeń po zastosowaniu filtrów. Jedno zadanie może mieć wiele prób i etapów.",
             scale=thresholds("blue", (1, color)))
    event_table(view, (0, 4, 24, 13), condition, True)
    table(view, "Wywołania według roli", (0, 17, 14, 9), f"""
        SELECT {AGENT} AS "Rola", count(*) AS "Liczba", count(*) FILTER (WHERE {FAIL}) AS "Błędy",
          100.0 * count(*) FILTER (WHERE {FAIL}) / count(*) AS "Odsetek",
          count(*) FILTER (WHERE result = 'rework') AS "Do poprawy", {P95} AS "P95"
        {steps} AND kind = 'agent' GROUP BY agent ORDER BY count(*) DESC
    """, "Błędy obejmują blokady i przerwania. Odsetek dotyczy tylko przefiltrowanych wyników.",
          field("Odsetek", unit="percent", decimals=1), field("P95", unit="ms"))
    table(view, "Czas według etapu", (14, 17, 10, 9), f"""
        SELECT {KIND} AS "Etap", count(duration_ms) AS "Pomiary",
          avg(duration_ms) AS "Średnia", {P95} AS "P95", max(duration_ms) AS "Maks."
        {steps} AND duration_ms IS NOT NULL GROUP BY kind ORDER BY max(duration_ms) DESC
    """, "Czas od rozpoczęcia do zakończenia. Etapy mogą na siebie zachodzić.",
          *(field(c, unit="ms") for c in ("Średnia", "P95", "Maks.")))
    table(view, "Self Fix · historia napraw", (0, 26, 24, 8), f"""
        SELECT at AS "Czas", project AS "Projekt", coalesce(sprint, '-') AS "Sprint",
          coalesce(task, '-') AS "Zadanie", attempt AS "Próba", result AS "Wynik", reason AS "Szczegóły"
        {steps} AND kind = 'self_fix' ORDER BY at DESC LIMIT 80
    """, "Historia napraw zgodna z wybranymi filtrami. Wyczyść ID, aby zobaczyć również naprawy bez identyfikatora.",
          field("Czas", unit="time:DD.MM HH:mm:ss"), mapped("Wynik", RESULTS),
          link("Zadanie", TASK_LINK, "Pokaż zadanie"))
    return view


def http():
    view = dashboard("sf-http", "Fabryka · HTTP i wyjątki")
    view["templating"]["list"] = [
        selector("project", "Projekt", """
            SELECT project FROM sf_projects UNION SELECT project FROM sf_http
            UNION SELECT project FROM sf_exceptions UNION SELECT 'Factory'"""),
        selector("environment", "Środowisko", """
            SELECT name FROM (VALUES ('portal'), ('dev'), ('stage'), ('prod')) AS env(name)"""),
        selector("status", "Klasa HTTP", """
            SELECT label AS __text, code AS __value FROM (VALUES
              ('1xx','1xx'), ('2xx','2xx'), ('3xx','3xx'), ('4xx','4xx'), ('5xx','5xx'),
              ('Inne','other')) AS statuses(label, code)"""),
        {"name": "trace", "type": "textbox", "label": "ID śladu HTTP", "query": "",
         "current": {"text": "", "value": ""}, "options": []},
    ]
    scope = WINDOW + """
        AND environment IN (${environment:sqlstring})
        AND (trim(${trace:sqlstring}) = '' OR trace_id = lower(trim(${trace:sqlstring})))"""
    requests = "FROM sf_http WHERE " + scope + """
        AND CASE WHEN status BETWEEN 100 AND 599 THEN (status / 100)::text || 'xx'
                 ELSE 'other' END IN (${status:sqlstring})"""
    faults = "FROM sf_exceptions WHERE " + scope
    median = "percentile_cont(0.5) WITHIN GROUP (ORDER BY duration_ms)"
    stat(view, "Żądania HTTP", (0, 0, 4, 4), f"SELECT count(*) {requests}",
         "Żądania zarejestrowane przez serwer wejściowy w wybranym okresie.")
    for x, code, label, color in [(4, 400, "4xx · klient", "orange"), (8, 500, "5xx · serwer", "red")]:
        stat(view, label, (x, 0, 4, 4),
             f"SELECT count(*) {requests} AND status BETWEEN {code} AND {code + 99}",
             f"Liczba odpowiedzi HTTP z kodem od {code} do {code + 99}.",
             scale=thresholds("green", (1, color)))
    stat(view, "Wyjątki .NET", (12, 0, 4, 4), f"SELECT count(*) {faults}",
         "Wyjątki z monitorowanych aplikacji ASP.NET Core. Filtr klasy HTTP dotyczy tylko żądań.",
         scale=thresholds("green", (1, "red")))
    for x, label, expr, pct in [(16, "Mediana", median, 50), (20, "P95", P95, 95)]:
        stat(view, f"{label} odpowiedzi", (x, 0, 4, 4), f"SELECT {expr} {requests}",
             f"{pct}% zmierzonych żądań zakończyło się w tym czasie lub szybciej.", "ms", digits=1)
    chart(view, "Ruch przychodzący · co 5 min", (0, 4, 13, 8), f"""
        SELECT {BUCKET} AS "time", count(*) FILTER (WHERE status BETWEEN 200 AND 299) AS "2xx",
          count(*) FILTER (WHERE status BETWEEN 300 AND 399) AS "3xx",
          count(*) FILTER (WHERE status BETWEEN 400 AND 499) AS "4xx",
          count(*) FILTER (WHERE status BETWEEN 500 AND 599) AS "5xx",
          count(*) FILTER (WHERE status NOT BETWEEN 200 AND 599) AS "Pozostałe"
        {requests} GROUP BY 1 ORDER BY 1
    """, "Liczba żądań według klasy odpowiedzi. Pozostałe obejmują m.in. odpowiedzi 1xx.", "short",
          {"2xx": "blue", "3xx": "purple", "4xx": "orange", "5xx": "red", "Pozostałe": "gray"}, bars=True)
    chart(view, "Czas odpowiedzi · co 5 min", (13, 4, 11, 8), f"""
        SELECT {BUCKET} AS "time", {median} AS "Mediana", {P95} AS "P95"
        {requests} AND duration_ms IS NOT NULL GROUP BY 1 ORDER BY 1
    """, "Czas obsługi żądań mierzony przez serwer wejściowy.", "ms", {"Mediana": "blue", "P95": "purple"})

    time_field = field("Czas", unit="time:DD.MM HH:mm:ss.SSS", custom__width=170)
    drilldown = link("ID śladu", HTTP + "?from=${__from}&to=${__to}&var-trace=${__value.raw}",
                     "Pokaż żądania i wyjątki o tym ID")
    details = (time_field, field("Projekt", custom__width=125), field("Środowisko", custom__width=110),
               field("Metoda", custom__width=85), drilldown)
    for y, title, condition, limit in [
        (12, "Ostatnie błędy HTTP", "AND status BETWEEN 400 AND 599", 80),
        (39, "Żądania przychodzące", "", 300),
    ]:
        detail = """(SELECT e.exception_type FROM sf_exceptions e
                     WHERE e.trace_id = sf_http.trace_id AND e.project = sf_http.project
                       AND e.environment = sf_http.environment
                     ORDER BY e.handled, e.at LIMIT 1) AS "Wyjątek .NET" """ if condition else 'bytes_sent AS "Rozmiar"'
        table(view, title, (0, y, 24, 9 if condition else 12), f"""
            SELECT at AS "Czas", project AS "Projekt", environment AS "Środowisko", status AS "HTTP",
              method AS "Metoda", route AS "Trasa", duration_ms AS "Czas odpowiedzi",
              {detail}, trace_id AS "ID śladu"
            {requests} {condition} ORDER BY at DESC, id LIMIT {limit}
        """, f"Ostatnie {limit} wpisów. Trasy są zanonimizowane. Kliknij dostępne ID śladu, "
              "aby zobaczyć także powiązane wyjątki. Wyczyść pole ID, aby wrócić do wszystkich wpisów.",
              *details, field("HTTP", custom__width=75, custom__cellOptions={"type": "color-text"},
                              color={"mode": "thresholds"},
                              thresholds=thresholds("blue", (400, "orange"), (500, "red"))),
              field("Czas odpowiedzi", custom__width=145, unit="ms", decimals=1),
              field("Rozmiar", custom__width=95, unit="bytes"))
    table(view, "Wyjątki ASP.NET Core", (0, 21, 24, 9), f"""
        SELECT at AS "Czas", project AS "Projekt", environment AS "Środowisko",
          CASE WHEN handled THEN 'yes' WHEN NOT handled THEN 'no' END AS "Obsłużony",
          exception_type AS "Typ lub rodzina błędu", frame AS "Miejsce w kodzie", method AS "Metoda",
          trace_id AS "ID śladu" {faults} ORDER BY at DESC, id LIMIT 200
    """, "Ostatnie 200 wyjątków niezależnie od klasy HTTP. Kliknij ID śladu, aby znaleźć "
          "powiązane żądanie. Kod 0x… oznacza rodzinę ustaloną z HRESULT, gdy dokładny typ jest niedostępny. "
          "Treść wyjątku jest pomijana.",
          *details, mapped("Obsłużony", {"yes": ("Tak", "blue"), "no": ("Nie", "red")}))
    table(view, "Najwolniejsze trasy · P95", (0, 30, 14, 9), f"""
        SELECT project AS "Projekt", method AS "Metoda", route AS "Trasa", count(*) AS "Żądania",
          count(*) FILTER (WHERE status BETWEEN 500 AND 599) AS "5xx", {P95} AS "P95"
        {requests} AND duration_ms IS NOT NULL GROUP BY project, method, route
        ORDER BY "P95" DESC, count(*) DESC LIMIT 30
    """, "Do 30 tras o najwyższym P95 w wybranych środowiskach. Liczba żądań określa wielkość próby.",
          field("P95", unit="ms", decimals=1), field("Żądania", custom__width=85),
          field("Metoda", custom__width=85), field("5xx", custom__width=65))
    table(view, "Najczęstsze wyjątki .NET", (14, 30, 10, 9), f"""
        SELECT exception_type AS "Typ lub rodzina błędu", count(*) AS "Liczba",
          count(*) FILTER (WHERE NOT handled) AS "Nieobsłużone", max(at) AS "Ostatnio"
        {faults} GROUP BY exception_type ORDER BY count(*) DESC, max(at) DESC LIMIT 30
    """, "Do 30 najczęstszych typów wyjątków niezależnie od klasy odpowiedzi HTTP.",
          field("Liczba", custom__width=75), field("Nieobsłużone", custom__width=125),
          field("Ostatnio", unit="time:DD.MM HH:mm:ss", custom__width=140))
    view["panels"].sort(key=lambda p: (p["gridPos"]["y"], p["gridPos"]["x"]))
    return view


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("output", type=Path)
    output = parser.parse_args().output
    output.mkdir(parents=True, exist_ok=True)
    for dashboard_data in (overview(), traces(), http()):
        (output / (dashboard_data["uid"] + ".json")).write_text(
            json.dumps(dashboard_data, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")
