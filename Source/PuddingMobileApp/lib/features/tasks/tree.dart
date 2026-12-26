import '../../app/state.dart';

const priorities = {'p0': 'P0', 'p1': 'P1', 'p2': 'P2', 'p3': 'P3'};
const taskStatuses = {
  'Backlog': '待开始',
  'Ready': '就绪',
  'InProgress': '进行中',
  'Blocked': '受阻',
  'NeedsReview': '待我确认',
  'Completed': '已完成',
  'Failed': '失败',
  'Closed': '已关闭',
  'Cancelled': '已取消',
  'Archived': '已归档'
};
String progress(Json task) => switch (task.str('status').toLowerCase()) {
      'inprogress' || 'assigned' || 'reserved' || 'running' => '进行中',
      'completed' || 'closed' => '已完成',
      'waiting_human' || 'needsreview' => '待我确认',
      'blocked' || 'failed' => '受阻',
      'archived' => '已归档',
      'cancelled' => '已取消',
      'paused' => '已暂停',
      _ => '待开始'
    };
String agentName(MobileState s, Json t) =>
    s.agents
        .where((a) => a['agentId'] == t['preferredAgentId'])
        .firstOrNull
        ?.str('name') ??
    t.str('preferredAgentId', '未指派');

class TaskTree {
  final Map<String, Json> byId;
  final children = <String, List<String>>{};
  TaskTree(List<Json> tasks)
      : byId = {for (final t in tasks) t.str('taskId'): t} {
    for (final e in byId.entries) {
      final parent = e.value.str('parentTaskId');
      (children[byId.containsKey(parent) ? parent : ''] ??= []).add(e.key);
    }
  }
  Set<String> descendants(String root) {
    final ids = <String>{}, pending = [root];
    while (pending.isNotEmpty) {
      final id = pending.removeLast();
      if (ids.add(id)) {
        pending.addAll(children[id] ?? []);
      }
    }
    return ids;
  }

  List<(String, int, bool)> flatten(Set<String> expanded,
      [bool Function(Json)? matches]) {
    final visible = matches == null ? null : <String>{};
    if (matches != null) {
      for (final e in byId.entries.where((e) => matches(e.value))) {
        var id = e.key;
        while (byId.containsKey(id) && visible!.add(id)) {
          id = byId[id]!.str('parentTaskId');
        }
      }
    }
    final lines = <(String, int, bool)>[], seen = <String>{};
    void visit(String id, int depth) {
      if (!seen.add(id) || visible != null && !visible.contains(id)) {
        return;
      }
      lines.add((id, depth, false));
      if (expanded.contains(id) || visible != null) {
        for (final child in children[id] ?? <String>[]) {
          visit(child, depth + 1);
        }
        lines.add((id, depth, true));
      }
    }

    for (final root in children[''] ?? <String>[]) {
      visit(root, 0);
    }
    return lines;
  }
}

Map<String, String> names(List<Json> list, String key) => {
      for (final item in list)
        item.str(key): item.str('name', item.str('title', item.str(key)))
    };
Future<Map<String, String>> policies(MobileState s) async => names(
    rows(await s.api.get('${s.api.root}/dispatch-policy-templates')),
    'templateId');
