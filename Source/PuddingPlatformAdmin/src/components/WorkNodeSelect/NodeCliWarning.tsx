import { Alert } from 'antd';
import React from 'react';

export function NodeCliWarning({ missing, action }: {
  missing?: string;
  action?: React.ReactNode;
}) {
  if (!missing) return null;
  return (
    <Alert
      showIcon
      type="warning"
      style={{ marginTop: 8 }}
      message={`该节点未检测到 ${missing}，智能体可能无法运行。`}
      description="请改选支持此工具的节点，或在目标节点安装后重新连接。"
      action={action}
    />
  );
}
