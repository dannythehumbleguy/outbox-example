import csv
import subprocess
import sys
import time
from pathlib import Path

database = sys.argv[1]
metrics = []


def run(*args):
    return subprocess.check_output(args, text=True, timeout=3).strip()


def container(name):
    return run("docker", "ps", "-q", "--filter", f"label=com.amazonaws.ecs.container-name={name}")


def postgres():
    sql = """
        SELECT count(*) FILTER (WHERE state = 'active'),
               count(*) FILTER (WHERE wait_event_type = 'Lock'),
               count(*) FILTER (WHERE state LIKE 'idle in transaction%'),
               coalesce(max(extract(epoch FROM now() - xact_start)), 0),
               coalesce(max(extract(epoch FROM now() - query_start)) FILTER (WHERE state = 'active'), 0),
               count(*) FILTER (WHERE backend_type = 'autovacuum worker'),
               (SELECT sum(autovacuum_count) FROM pg_stat_user_tables),
               (SELECT sum(n_dead_tup) FROM pg_stat_user_tables),
               (SELECT deadlocks FROM pg_stat_database WHERE datname = current_database())
        FROM pg_stat_activity
        WHERE datname = current_database() AND pid <> pg_backend_pid()
    """
    result = run("docker", "exec", container("postgres"), "psql", "-XAtw", "-U", "postgres",
                 "-d", database, "-c", sql)
    names = ["active", "lock_waiters", "idle_in_transaction", "oldest_transaction_seconds",
             "longest_query_seconds", "autovacuum_workers", "autovacuums_total", "dead_tuples", "deadlocks_total"]
    return dict(zip(names, map(float, result.split("|"))))


def pgbouncer():
    command = 'PGPASSWORD="$DB_PASSWORD" psql -Xw --csv -h 127.0.0.1 -U postgres -d pgbouncer'
    output = run("docker", "exec", container("pgbouncer"), "sh", "-c",
                 command + ' -c "SHOW POOLS" -c "SHOW STATS"')
    pools, stats = output.split("\ndatabase,total_server_assignment_count,")
    pool = next(r for r in csv.DictReader(pools.splitlines()) if r["database"] == database)
    rows = csv.DictReader(("database,total_server_assignment_count," + stats).splitlines())
    stat = next(r for r in rows if r["database"] == database)
    values = {k: int(pool[k]) for k in ("cl_active", "cl_waiting", "sv_active", "sv_idle", "sv_used")}
    values["maxwait_seconds"] = int(pool["maxwait"]) + int(pool["maxwait_us"]) / 1e6
    for key in ("avg_xact_time", "avg_query_time", "avg_wait_time"):
        values[key + "_seconds"] = int(stat[key]) / 1e6
    return values


for source, collect in (("postgres", postgres), ("pgbouncer", pgbouncer)):
    try:
        values = collect()
        values["up"] = 1
    except Exception as error:
        print(source, error, file=sys.stderr)
        values = {"up": 0}
    metrics.extend(f"lab_{source}_{name} {value}" for name, value in values.items())

metrics.append(f"lab_database_sample_timestamp_seconds {int(time.time())}")
target = Path("/opt/outbox/metrics/database.prom")
temp = target.with_suffix(".tmp")
temp.write_text("\n".join(metrics) + "\n")
temp.replace(target)
