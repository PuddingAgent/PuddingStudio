import 'package:material_ui/material_ui.dart';

import '../../app/theme.dart';
import '../../core/config/models.dart';

String taskKey(Json task) {
  final key = task.str('displayKey').trim();
  if (key.isNotEmpty) return key.startsWith('#') ? key : '#$key';
  final number = task.number('taskNumber');
  final sub = task.number('subtaskNumber');
  if (number > 0) {
    return sub > 0
        ? '#${number}_${sub.toString().padLeft(2, '0')}'
        : '#$number';
  }
  final id = task.str('taskId');
  return '#${id.length > 8 ? id.substring(0, 8) : id}';
}

String taskLabel(Json task) => '${taskKey(task)} ${task.str("title")}'.trim();

const _severity = {
  'blocker': ('致命 S0', 0xffa8071a, 0xffffffff),
  'critical': ('严重 S1', 0xfffff1f0, 0xffcf1322),
  'major': ('一般 S2', 0xfffff7e6, 0xffa34b00),
  'minor': ('轻微 S3', 0xfffeffe6, 0xff876800),
};

class TaskIdentity extends StatelessWidget {
  const TaskIdentity(this.task, {super.key});
  final Json task;

  @override
  Widget build(BuildContext context) {
    final severity = _severity[task['defectSeverity']];
    return Wrap(
      spacing: 5,
      runSpacing: 4,
      crossAxisAlignment: WrapCrossAlignment.center,
      children: [
        Tag(taskKey(task)),
        if (task['workItemKind'] == 'defect') ...[
          _badge('BUG', 0xffcf1322, 0xffffffff),
          if (severity != null) _badge(severity.$1, severity.$2, severity.$3),
        ],
      ],
    );
  }

  Widget _badge(String text, int background, int foreground) => Container(
    padding: const EdgeInsets.symmetric(horizontal: 6, vertical: 3),
    decoration: BoxDecoration(
      color: Color(background),
      borderRadius: BorderRadius.circular(4),
    ),
    child: Text(
      text,
      style: TextStyle(
        color: Color(foreground),
        fontSize: 12,
        fontWeight: FontWeight.w700,
      ),
    ),
  );
}
