# Pudding.Connectors 代码地图

> [Source](../code_map.md) · HTTP、Webhook、WebSocket 与 MQTT 渠道

- [ConnectorHost](ConnectorHost.cs) 接收入口回调，负责连接器注册、启停和诊断。
- [HTTP](HttpConnector.cs)、[Webhook](WebhookConnector.cs) 和 [WebSocket](WebSocketConnector.cs) 负责通道协议转换。
- [MQTT](MqttConnector.cs) 独立处理订阅。HTTP 控制器位于 [API](../PuddingStudio.Api/code_map.md)。
