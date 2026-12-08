# M0-03 线 A 验证

范围包括 POC-R4-04 PostgreSQL Kernel、POC-R4-05 HTTP V2 与 Intent 的模拟 Owner，以及 POC-R4-08 Ticket/Fence/撤权的 PRE。验收依据为 R4 FINAL_05 的 `M0_PoC_Catalog.json`，Ticket/Fence 使用其中 FINAL_04 的 `Control_Protocol_Catalog.json` 和 `Trust_and_Release_Contract.md`。

## 复现

在 Linux `/srv/cp6/worktrees/agent-dev-1` 使用已登记的 `cp6dev` 线 A 席位。POC-R4-09 PRE 已完成，席位提供 `cp6_agent_s1_test` 和独立锚数据库 `cp6_agent_s1_anchor` 的 PostgreSQL 18.6 Unix socket，以及只读角色凭据挂载。构建限定 1.5 CPU、6 GiB、192 个任务。测试在隔离网络容器内运行，模拟 Owner 使用该容器内的 IPv4 回环临时端口。

```bash
seat=/srv/cp6/artifacts/cp6-agent/m0-03/seat
project=tests/CP6.Agent.M0.KernelProbe/CP6.Agent.M0.KernelProbe.csproj
probe=tests/CP6.Agent.M0.KernelProbe/bin/Release/net10.0/CP6.Agent.M0.KernelProbe.dll
"$seat" a build restore "$project" --configfile NuGet.Config --locked-mode --disable-parallel
"$seat" a build build "$project" --no-restore -c Release -m:2
"$seat" a run "$probe" kernel
"$seat" a run "$probe" intent
"$seat" a run "$probe" ticket
```

各模式验证数据库角色和登记标记，创建随机命名的临时 schema，结束时检查清理结果。日志使用合成业务键及角色名。Ticket 私钥在签发子进程内生成，证据只记录算法、测试 key 版本与断言结果。

## 验收范围

| 项目 | 可复现覆盖 | 后续验收 |
| --- | --- | --- |
| POC-R4-04 / R3 POC-03、06 | 两个登录角色的受信映射、六表 FORCE RLS、自填 GUC、连接池归还与复用、租户复合键及单开放 Task/Attempt。两个真实 Worker 进程竞争、数据库时钟下租约过期、旧代 CAS。父子额度锁竞争、同键同异摘要、未知费用占用与实际超额结算。事件早到、去重、等值超时、新进程恢复和原子归还槽。迁移回滚及重放。 | EF 映射、独立 Run 行及完整的任务状态机、生产 DDL 和多级子额度在 M1 对应卡验证。 |
| POC-R4-05 / R3 POC-04 | 复用 `AgentOwnerTransport`，模拟 Owner 进程在数据库提交前后分别退出。统计登记与 HTTP POST，测试独立 GET、跨主体限读、404 保持未知、同摘要并发登记和异摘要冲突。持久无效果确认及封口后允许新回合，已提交效果保留原字节。 | POC-R4-06、07 和 08 FINAL 接续实际 Main/CRM Owner，验证其独立部署的授权、端点与封口合同。 |
| POC-R4-08 PRE / R3 POC-05、07 | 测试数据库登录映射至 NHI，检查 PDP、目标登记、目前作用域及 ES256 JWS 候选，验证受众、类型、算法、key 版本、时效、审批、摘要、登记以及五类 Fence 精确匹配。独立锚拒绝 Runtime 身份，实测登记事务前后子进程退出，发放前再次检查锚，并拒绝旧、未知、缺失或已停止的状态。 | POC-R4-08 FINAL 依赖实际 Owner、O01/O02 竞争、目标撤权覆盖及 ACK，恢复演练须独立恢复 Runtime/Control 及 Owner 的存量备份。mTLS、生产信任根、密钥保管/轮换和时钟偏差参数仍待验证。 |

外部证据路径为 `/srv/cp6/evidence/cp6-agent/m0-03/line-a/`。运行输出分别为 `04-kernel.log`、`05-intent.log` 和 `08-ticket-pre.log`。项目内 SQL 为合成验证使用，真实业务状态与生产部署另行记录。
