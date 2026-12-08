# M0-03 线 B 框架探针

POC-R4-02 使用同一套合成库存夹具比较 Microsoft Agent Framework（MAF）和轻量适配器。两套应用分别构建，链接相同的夹具、断言和 PostgreSQL 检查点源文件。Platform / .NET 10 前置依赖基线沿用 M0-02 的 `ce505a80291789161d382c00d88f2cb542963f4c`。

## 复现

使用线 B 席位执行。构建使用经签名校验的 NuGet 源，运行使用网络为 `none` 的容器。数据库仅通过 UNIX socket 访问，验证库名、socket 路径和数据库标记后分配独立随机命名的 schema，完成后核对该 schema 已清理。每个实际模型调用都走同一个 Mock 边界。数据库密码在运行时从角色文件读取。

```bash
seat=/srv/cp6/artifacts/cp6-agent/m0-03/seat
probe=tests/CP6.Agent.M0.FrameworkProbe
for variant in Framework Lightweight; do
  "$seat" b build restore "$probe/$variant/$variant.csproj" --configfile NuGet.Config --locked-mode --disable-parallel
  "$seat" b build build "$probe/$variant/$variant.csproj" -c Release --no-restore
  "$seat" b run "$probe/$variant/bin/Release/net10.0/$variant.dll"
done
```

两份应用输出位于席位的 `output` 目录。线 B 证据存档见 `/srv/cp6/evidence/cp6-agent/m0-03/line-b/`，包含合并比较、逐事件调用和分派轨迹、锁定还原、构建、运行、签名和包摘要。

## 比较

两套方案各通过 12 个用例，结果相同。各有 16 次 Mock 入口，其中 14 次完成分派登记，2 次被拦截。每套共正式采用 8 次，CP6 分派合成读取一次，SDK 执行工具零次。

| 场景 | 每套实测结果 |
| --- | --- |
| 读取建议 | 完整建议正式采用，CP6 执行一次合成读取。 |
| 结构化写建议 | 两个并发采用请求中仅一个成功，正式采用保存草案。 |
| 部分流、未授权工具与草案 | 缺失流结束、要求调用工具和越权写草案均无法采用。框架可见的模拟工具执行计数为零。 |
| 未登记模型 | 在 Mock 入口被拦截，实际调用零次。 |
| 瞬态失败与重试 | SDK 收到错误后仅产生一次入口。测试再以相同登记模拟 SDK 重试并观察到阻断。由 CP6 创建第二次登记、切换 Mock 提供方后采用。 |
| 迟到结果 | 原流暂停在首帧，第二次登记换 Mock 提供方并完成采用。原流释放后无法登记候选或采用。 |
| prepare、send、候选已持久化、adopt 后中断 | 原 worker 发送信号给自身并退出。恢复 worker 从 PostgreSQL 读取状态：复用未发送登记、创建显式新登记、直接采用已持久化候选、识别已采用记录。每个修订只采用一次。 |

`Microsoft.Agents.AI` 固定在 `1.29.0`，实测 Microsoft 作者签名和 NuGet 仓库复签有效。两个应用共用 `Microsoft.Extensions.AI.Abstractions 11.0.1` 与 `Npgsql 10.0.4`（与 M0-02 使用的 Npgsql 版本一致）。MAF 锁文件包含 18 个包，其中 3 个直接引用。轻量版本包含 4 个包，其中 2 个直接引用。两个锁文件的包集合与各自运行时依赖清单一致。MAF 多引入 14 个包。MAF 使用真实 `ChatClientAgent.RunStreamingAsync`，设置 `UseProvidedChatClientAsIs = true` 并断言框架保留同一已计量客户端。[NuGet 包](https://www.nuget.org/packages/Microsoft.Agents.AI/1.29.0) · [ChatClientAgent 选项](https://learn.microsoft.com/en-us/dotnet/api/microsoft.agents.ai.chatclientagentoptions.useprovidedchatclientasis?view=agent-framework-dotnet-latest)

## 选择与范围

建议 AG-M1-07、AG-M1-08 和 AG-M1-12 初期采用轻量适配器。实测场景的授权、调用登记、候选校验和恢复由两套方案共用的 CP6 代码实现。MAF 额外引入框架包装选项、流输出语义及依赖升级验证。此轮实测约束下，MAF 也通过了硬条件，可保留为以后有编排需求时的选项。

运行范围为合成夹具和同一 PostgreSQL 实例中的跨进程恢复。真实供应商的重试、限流、计费和结构化响应由 POC-R4-03 实测。Owner 的真实业务副作用由 POC-R4-06、POC-R4-07 实测。跨数据库备份和灾难恢复由 POC-R4-08 负责。框架的会话和工作流功能未投入运行。
