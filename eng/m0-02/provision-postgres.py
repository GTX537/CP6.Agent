#!/usr/bin/env python3
"""在 cp6dev 为 Agent 初始化独立的非生产 PostgreSQL。"""
import os
from pathlib import Path
import re
import secrets
import socket
import subprocess
import sys
import time

NAME = "cp6-agent-m0-postgres"
HOST = "127.0.0.1"
PORT = "15432"
ROOT = Path("/srv/cp6/artifacts/cp6-agent/m0-02")
SECRET_DIR = ROOT / "db-secrets"
ADMIN = "postgres"
DATABASES = {
    "cp6_agent_dev": ("cp6_agent_dev_migration", "agent_runtime", ("cp6_agent_dev_runtime",)),
    "cp6_agent_dev_control": ("cp6_agent_dev_control_migration", "agent_control", ("cp6_agent_dev_control",)),
    "cp6_agent_test": ("cp6_agent_test_migration", "agent_runtime", ("cp6_agent_test_runtime", "cp6_agent_test_runtime_b")),
    "cp6_agent_test_control": ("cp6_agent_test_control_migration", "agent_control", ("cp6_agent_test_control",)),
}

def docker(*args, capture=False):
    return subprocess.run(["docker", *args], check=True, text=True, capture_output=capture).stdout

def psql(db, sql, role=ADMIN):
    env = os.environ | {
        "PGPASSWORD": (SECRET_DIR / role).read_text().strip(),
        "PGCONNECT_TIMEOUT": "2",
        "PGSSLMODE": "disable",
    }
    return subprocess.run(
        ["psql", "-X", "-w", "-v", "ON_ERROR_STOP=1", "-h", HOST, "-p", PORT, "-U", role, "-d", db],
        input=sql, env=env, capture_output=True, text=True, timeout=30,
    )

def apply(db, statements):
    result = psql(db, statements)
    if result.returncode:
        # 仅输出返回码和语句类别，避免转存任何口令或连接串。
        raise RuntimeError(f"{db} 权限初始化失败，psql 返回 {result.returncode}")

def main(image):
    if socket.gethostname() != "cp6dev" or docker("context", "show", capture=True).strip() != "rootless":
        raise SystemExit("仅允许在 cp6dev 的 rootless Docker 中初始化。")
    if not re.fullmatch(r"(?:docker\.io/library/)?postgres@sha256:[a-f0-9]{64}", image):
        raise SystemExit("需要固定的 PostgreSQL 官方镜像摘要。")
    for kind, name in [("container", NAME), ("network", NAME), ("volume", NAME)]:
        result = subprocess.run(["docker", kind, "inspect", name], capture_output=True)
        if result.returncode == 0:
            raise SystemExit(f"{kind} 已存在，保留现有资源。")
    if subprocess.run(["ss", "-lntH", "sport = :" + PORT], capture_output=True, check=True).stdout:
        raise SystemExit("端口已占用。")
    SECRET_DIR.mkdir(mode=0o700, parents=True, exist_ok=False)
    roles = sorted({r for migration, _, members in DATABASES.values() for r in (migration, *members)})
    for role in [ADMIN, *roles]:
        (SECRET_DIR / role).write_text(secrets.token_hex(32) + "\n")
    docker("network", "create", "--label", "org.cp6.project=agent", NAME)
    docker("volume", "create", "--label", "org.cp6.project=agent", NAME)
    docker(
        "run", "-d", "--name", NAME, "--label", "org.cp6.project=agent", "--network", NAME,
        "--restart", "unless-stopped", "--cpus", "2", "--memory", "2g", "--pids-limit", "128",
        "--shm-size", "128m", "--publish", f"{HOST}:{PORT}:5432",
        "--mount", f"type=volume,source={NAME},target=/var/lib/postgresql",
        "--mount", f"type=bind,source={SECRET_DIR / ADMIN},target=/run/agent-postgres-password,readonly",
        "-e", "POSTGRES_PASSWORD_FILE=/run/agent-postgres-password",
        "-e", "POSTGRES_INITDB_ARGS=--auth-host=scram-sha-256 --auth-local=scram-sha-256",
        image, "-c", "max_connections=40", "-c", "log_statement=none",
    )
    for _ in range(30):
        if psql("postgres", "SELECT 1;").returncode == 0:
            break
        time.sleep(1)
    else:
        raise SystemExit("Agent PostgreSQL 未就绪。")
    apply("postgres", "SET log_min_error_statement TO panic;\n" + "\n".join(
        f"CREATE ROLE {role} LOGIN NOSUPERUSER NOCREATEDB NOCREATEROLE NOINHERIT NOREPLICATION NOBYPASSRLS CONNECTION LIMIT 6 "
        f"PASSWORD '{(SECRET_DIR / role).read_text().strip()}';"
        for role in roles
    ))
    apply("postgres", "REVOKE ALL ON DATABASE postgres, template1 FROM PUBLIC;")
    for db, (migration, schema, members) in DATABASES.items():
        allowed = ", ".join((migration, *members))
        apply("postgres", f"CREATE DATABASE {db}; REVOKE ALL ON DATABASE {db} FROM PUBLIC; GRANT CONNECT ON DATABASE {db} TO {allowed};")
        if db == "cp6_agent_test":
            apply("postgres", f"GRANT CREATE ON DATABASE {db} TO {migration};")
        apply(db,
              f"COMMENT ON DATABASE {db} IS 'cp6-agent-m0-02-nonproduction';"
              f"REVOKE ALL ON SCHEMA public FROM PUBLIC; CREATE SCHEMA {schema} AUTHORIZATION {migration};"
              f"GRANT USAGE ON SCHEMA {schema} TO {', '.join(members)};")
        print(f"{db}: {schema}; Migration={migration}; Connect/Usage={', '.join(members)}")
    print(f"容器={NAME} 地址={HOST}:{PORT} 镜像={image}")

if __name__ == "__main__":
    os.umask(0o077)
    if len(sys.argv) != 2:
        raise SystemExit("用法：python3 provision-postgres.py postgres@sha256:<digest>")
    main(sys.argv[1])
