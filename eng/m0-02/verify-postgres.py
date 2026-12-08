#!/usr/bin/env python3
"""核对四个非生产库的实际登录、授权矩阵和 Control 写入。"""
from pathlib import Path
import runpy
import secrets

provision = runpy.run_path(str(Path(__file__).with_name("provision-postgres.py")))
psql = provision["psql"]
databases = provision["DATABASES"]

def require(result, context):
    if result.returncode:
        raise SystemExit("验证失败：" + context)
    return result.stdout

for db, (migration, schema, members) in databases.items():
    for role in (migration, *members):
        require(psql(db, f"""
          DO $$ BEGIN
            IF current_database() <> '{db}' OR session_user <> '{role}'
               OR NOT has_schema_privilege('{schema}', 'USAGE')
               OR has_schema_privilege('{schema}', 'CREATE') <> {'true' if role == migration else 'false'}
               OR EXISTS (SELECT 1 FROM pg_auth_members WHERE member = session_user::regrole)
               OR EXISTS (SELECT 1 FROM pg_roles WHERE rolname=session_user AND
                 (rolsuper OR rolcreatedb OR rolcreaterole OR rolreplication OR rolbypassrls))
            THEN RAISE EXCEPTION 'unexpected permission'; END IF;
          END $$;
        """, role), role)
        for other in databases.keys() - {db}:
            rejected = psql(other, "SELECT 1;", role)
            if rejected.returncode == 0 or "permission denied for database" not in rejected.stderr:
                raise SystemExit(f"未拒绝跨库 {role} -> {other}")
        print(f"PASS {role} -> {db}.{schema}；CREATE={'yes' if role == migration else 'no'}；跨库拒绝=3")

control_db = "cp6_agent_test_control"
table = "agent_control.m0_" + secrets.token_hex(8)
require(psql(control_db, f"""
    BEGIN;
    CREATE TABLE {table} (key text PRIMARY KEY);
    GRANT SELECT, INSERT ON {table} TO cp6_agent_test_control;
    COMMIT;
""", "cp6_agent_test_control_migration"), "Control 迁移")
try:
    require(psql(control_db, f"""
        BEGIN;
        INSERT INTO {table} VALUES ('probe');
        DO $$ BEGIN
          IF (SELECT count(*) FROM {table}) <> 1 THEN RAISE EXCEPTION 'missing fixture'; END IF;
        END $$;
        ROLLBACK;
    """, "cp6_agent_test_control"), "Control 测试表读写")
    denied = psql(control_db, f"DELETE FROM {table};", "cp6_agent_test_control")
    if denied.returncode == 0 or "permission denied" not in denied.stderr:
        raise SystemExit("Control 获得未授予的 DELETE 权限。")
    print("PASS Control 角色在独立库内验证 INSERT、SELECT、回滚及 DELETE 拒绝")
finally:
    require(psql(control_db, f"DROP TABLE {table};", "cp6_agent_test_control_migration"), "Control 测试表清理")
