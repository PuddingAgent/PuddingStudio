import React from 'react';

export const LazyMermaidBlock = React.lazy(() => import('./MermaidBlock'));

interface RichBlockBoundaryProps {
  code: string;
  children: React.ReactNode;
  fallback: React.ReactNode;
}

// 独立处理懒加载错误，只让出错的围栏退回可复制的源码，保留同一条消息中的其他内容。
export class RichBlockBoundary extends React.Component<RichBlockBoundaryProps> {
  state = { failed: false };

  static getDerivedStateFromError() {
    return { failed: true };
  }

  componentDidUpdate(previous: RichBlockBoundaryProps) {
    if (this.state.failed && previous.code !== this.props.code) {
      this.setState({ failed: false });
    }
  }

  render() {
    if (!this.state.failed) return this.props.children;
    return (
      <div data-testid="richblock-fallback" role="note">
        可视化内容暂时无法显示，可以先复制原文。
        {this.props.fallback}
      </div>
    );
  }
}
