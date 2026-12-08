# CP6.Agent

cp6dev 上的 .NET 10 工程骨架。基础设施采用 PostgreSQL，使用 EF Core 和 Npgsql。

在仓库根目录运行以下命令。Platform 从 cp6dev 上经正式发布记录核对的只读回读包源还原，公共依赖由 nuget.org 提供。

```bash
dotnet restore CP6.Agent.slnx --configfile NuGet.Config --locked-mode
dotnet build CP6.Agent.slnx --no-restore --configuration Release
dotnet run --project tests/CP6.Agent.PlatformProbe --no-build --configuration Release
```

接口探针核对 Platform 公共 API 和 Npgsql 提供程序，运行时无需启动业务服务或提供数据库连接。

## M0-02 非生产验证

在 cp6dev 上首次建立专属 PostgreSQL 资源时运行
`python3 eng/m0-02/provision-postgres.py "$(cat eng/m0-02/postgres.image)"`。
容器仅发布 `127.0.0.1:15432`。凭据由初始化脚本写入仓库外的专属目录。

```bash
LC_ALL=C python3 eng/m0-02/verify-postgres.py
dotnet run --project tests/CP6.Agent.PlatformProbe --no-build --configuration Release -- --m0-02
```

行为探针只连接 Agent 测试库和回环 HTTP 替身。测试迁移在独立临时 schema 中执行，测试结束后清理。
