# CP6.Agent

cp6dev 上的 .NET 10 工程骨架。基础设施采用 PostgreSQL，使用 EF Core 和 Npgsql。

在仓库根目录运行以下命令。Platform 从 cp6dev 上经正式发布记录核对的只读回读包源还原，公共依赖由 nuget.org 提供。

```bash
dotnet restore CP6.Agent.slnx --configfile NuGet.Config --locked-mode
dotnet build CP6.Agent.slnx --no-restore --configuration Release
dotnet run --project tests/CP6.Agent.PlatformProbe --no-build --configuration Release
```

接口探针核对 Platform 公共 API 和 Npgsql 提供程序，运行时无需启动业务服务或提供数据库连接。
