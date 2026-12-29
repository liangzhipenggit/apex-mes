# 车间展示站点契约

独立内网 HTTPS 同源站点。所有请求使用 `application/json`，修改会话的 POST 还须带 `X-Dashboard: 1`。
登录成功后由浏览器保管 HttpOnly、Secure、SameSite=Strict 的会话 Cookie，不在 URL 传递凭据。

- `POST /api/login`，请求 `{"account":"…","password":"…"}`，成功 `204`；错误凭据 `401`，没有看板权限 `403`，频率超限 `429`。
- `POST /api/logout`，成功 `204`，清除会话。
- `GET /api/reports`，返回 `DashboardInfo[]`，仅有已发布的标题和版本，不返回草稿。
- `GET /api/reports/{guid}`，返回 `DashboardSnapshot`，含 `report`（已发布版本与布局）、`data`（以组件 ID 索引的序列）、`asOfUtc`。布局与数据按同一个发布快照计算。

字段以 `Mes.Models/Dashboard.cs` 的 camelCase JSON 为准。查询需当前用户具备 `mes:dashboard:view`，读取含设备或工单的看板还分别要求 `mes:iot:report` 和 `mes:wo:view`。登录失效 `401`，无权限 `403`，停用或不存在 `404`，数据源异常 `503`。失败时不得继续显示已撤权的内容。此站点没有保存、发布、任意查询或设备操作接口。
