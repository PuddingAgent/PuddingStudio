import 'package:material_ui/material_ui.dart';

import 'state.dart';

ThemeData puddingTheme(Brightness brightness) {
  final dark = brightness == Brightness.dark;
  final colors = ColorScheme.fromSeed(
    seedColor: const Color(0xff076558),
    brightness: brightness,
  ).copyWith(primary: dark ? const Color(0xff78dbbc) : const Color(0xff00604e));
  final canvas = dark ? const Color(0xff101716) : const Color(0xfff3f6f5);
  return ThemeData(
    useMaterial3: true,
    colorScheme: colors,
    scaffoldBackgroundColor: canvas,
    appBarTheme: AppBarTheme(
      backgroundColor: canvas,
      surfaceTintColor: Colors.transparent,
      centerTitle: false,
      titleTextStyle: TextStyle(
        fontSize: 18,
        fontWeight: FontWeight.w700,
        color: colors.onSurface,
      ),
    ),
    visualDensity: VisualDensity.compact,
    cardTheme: CardThemeData(
      elevation: 0,
      margin: const EdgeInsets.only(bottom: 12),
      color: dark ? const Color(0xff1c2423) : Colors.white,
      shape: RoundedRectangleBorder(borderRadius: BorderRadius.circular(20)),
    ),
    navigationBarTheme: NavigationBarThemeData(
      height: 66,
      backgroundColor: colors.surface,
      indicatorColor: colors.primaryContainer,
    ),
    inputDecorationTheme: InputDecorationTheme(
      filled: true,
      fillColor: colors.surfaceContainerLow,
      border: OutlineInputBorder(
        borderRadius: BorderRadius.circular(14),
        borderSide: BorderSide.none,
      ),
    ),
    dividerColor: colors.outlineVariant,
  );
}

void toast(
  BuildContext context,
  String text, {
  String? label,
  VoidCallback? action,
}) {
  ScaffoldMessenger.of(context)
    ..hideCurrentSnackBar()
    ..showSnackBar(
      SnackBar(
        content: Text(text),
        action: action == null
            ? null
            : SnackBarAction(label: label ?? '重试', onPressed: action),
      ),
    );
}

String explain(Object e) => e is Problem ? e.message : '操作未完成，请检查连接与输入后重试';
Future<bool> attempt(
  BuildContext c,
  Future<void> Function() job, {
  String? success,
}) async {
  try {
    await job();
    if (success != null && c.mounted) {
      toast(c, success);
    }
    return true;
  } catch (e) {
    if (c.mounted) {
      toast(c, explain(e));
    }
    return false;
  }
}

Future<bool> confirm(
  BuildContext c,
  String title,
  String detail, {
  String yes = '确认',
}) async =>
    await showDialog<bool>(
      context: c,
      builder: (c) => AlertDialog(
        title: Text(title),
        content: Text(detail),
        actions: [
          TextButton(
            onPressed: () => Navigator.pop(c),
            child: const Text('返回'),
          ),
          FilledButton(
            onPressed: () => Navigator.pop(c, true),
            child: Text(yes),
          ),
        ],
      ),
    ) ??
    false;
Future<String?> prompt(
  BuildContext c,
  String title, {
  String value = '',
  String hint = '',
}) async {
  var text = value;
  return showDialog<String>(
    context: c,
    builder: (c) => StatefulBuilder(
      builder: (c, set) => AlertDialog(
        title: Text(title),
        content: TextFormField(
          autofocus: true,
          initialValue: value,
          maxLines: 3,
          decoration: InputDecoration(hintText: hint),
          onChanged: (v) => set(() => text = v.trim()),
        ),
        actions: [
          TextButton(
            onPressed: () => Navigator.pop(c),
            child: const Text('取消'),
          ),
          FilledButton(
            onPressed: text.isEmpty ? null : () => Navigator.pop(c, text),
            child: const Text('确认'),
          ),
        ],
      ),
    ),
  );
}

Future<String?> choose(
  BuildContext c,
  String title,
  Map<String, String> choices, {
  bool search = false,
}) async {
  String query = '';
  return showModalBottomSheet<String>(
    context: c,
    useSafeArea: true,
    isScrollControlled: true,
    showDragHandle: true,
    builder: (c) => StatefulBuilder(
      builder: (c, set) => Padding(
        padding: EdgeInsets.only(bottom: MediaQuery.viewInsetsOf(c).bottom),
        child: ConstrainedBox(
          constraints: BoxConstraints(
            maxHeight: MediaQuery.sizeOf(c).height * .65,
          ),
          child: ListView(
            shrinkWrap: true,
            padding: const EdgeInsets.fromLTRB(18, 0, 18, 30),
            children: [
              Heading(title),
              if (search)
                TextField(
                  decoration: const InputDecoration(
                    hintText: '搜索',
                    prefixIcon: Icon(Icons.search),
                  ),
                  onChanged: (v) => set(() => query = v),
                ),
              for (final e in choices.entries.where(
                (e) => e.value.toLowerCase().contains(query.toLowerCase()),
              ))
                ListTile(
                  title: Text(e.value),
                  trailing: const Icon(Icons.chevron_right),
                  onTap: () => Navigator.pop(c, e.key),
                ),
              if (choices.isEmpty)
                ListTile(
                  title: const Text('暂无可选项，请返回刷新后再试'),
                  trailing: const Text('返回'),
                  onTap: () => Navigator.pop(c),
                ),
            ],
          ),
        ),
      ),
    ),
  );
}

class Heading extends StatelessWidget {
  final String title;
  final Widget? trailing;
  const Heading(this.title, {this.trailing, super.key});
  @override
  Widget build(BuildContext c) => Padding(
        padding: const EdgeInsets.symmetric(vertical: 10),
        child: Row(
          children: [
            Expanded(
              child: Text(
                title,
                style:
                    const TextStyle(fontWeight: FontWeight.w800, fontSize: 20),
              ),
            ),
            if (trailing != null) trailing!,
          ],
        ),
      );
}

class Tag extends StatelessWidget {
  final String text;
  final Color? color;
  const Tag(this.text, {this.color, super.key});
  @override
  Widget build(BuildContext c) {
    final tint = color ?? Theme.of(c).colorScheme.primary;
    return Container(
      padding: const EdgeInsets.symmetric(horizontal: 9, vertical: 4),
      decoration: BoxDecoration(
        color: tint.withValues(alpha: .11),
        borderRadius: BorderRadius.circular(9),
      ),
      child: Text(
        text,
        style: TextStyle(
          fontSize: 12,
          fontWeight: FontWeight.w700,
          color: tint,
        ),
      ),
    );
  }
}

class Panel extends StatelessWidget {
  final List<Widget> children;
  final Color? color;
  const Panel(this.children, {this.color, super.key});
  @override
  Widget build(BuildContext c) => Card(
        color: color,
        child: Padding(
          padding: const EdgeInsets.all(16),
          child: Column(
            crossAxisAlignment: CrossAxisAlignment.stretch,
            children: children,
          ),
        ),
      );
}

class Retry extends StatelessWidget {
  final String message;
  final VoidCallback refresh;
  const Retry(this.message, this.refresh, {super.key});
  @override
  Widget build(BuildContext c) => ListTile(
        title: Text(message),
        leading: const Icon(Icons.sync_problem),
        trailing: TextButton(onPressed: refresh, child: const Text('重试')),
      );
}
