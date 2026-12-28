import { render } from '@testing-library/react';
import { StyleProvider } from 'antd-style';
import * as React from 'react';

// These workflow tests exercise DOM actions and requests. Keep generated Ant styles
// off the jsdom document so each role lookup doesn't recalculate the entire theme.
export function renderTaskView(ui: React.ReactElement) {
  const styles = document.createElement('div');
  function TaskStyles({ children }: React.PropsWithChildren) {
    return <StyleProvider container={styles}>{children}</StyleProvider>;
  }
  return render(ui, { wrapper: TaskStyles });
}
