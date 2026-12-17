import 'dart:io';

import 'package:file_picker/file_picker.dart';
import 'package:flutter/material.dart';
import 'package:path/path.dart' as p;

import 'desk_session.dart';

/// "Save to": the folder on this phone that copies from the PC go to. Returns the folder, or null.
/// Anything outside the Lookit folder needs "All files access", so the person is told first.
Future<String?> chooseSaveFolder(BuildContext context, DeskSession session) async {
  final hub = session.hub;
  final has = await hub.storage.hasAllFiles();
  final lookit = await session.ensureLocalRoot();
  final folders = has ? await hub.storage.publicFolders() : const <String, String>{};
  final volumes = has ? (await hub.storage.volumes()).where((v) => v.removable).toList() : const [];
  if (!context.mounted) return null;
  final remembered = hub.saveFolder;
  String? choice;
  final result = await showModalBottomSheet<String>(
    context: context,
    isScrollControlled: true,
    showDragHandle: true,
    builder: (sheet) => SafeArea(
      child: ListView(
        shrinkWrap: true,
        children: [
          const ListTile(title: Text('Save to', style: TextStyle(fontSize: 18, fontWeight: FontWeight.w600))),
          if (!has)
            const ListTile(
              leading: Icon(Icons.info_outline),
              title: Text('To save outside the Lookit folder, Lookit needs “All files access”.'),
            ),
          ListTile(
            leading: const Icon(Icons.folder_special_outlined),
            title: const Text('Lookit folder'),
            selected: remembered.isEmpty || remembered == lookit,
            onTap: () => Navigator.pop(sheet, lookit),
          ),
          for (final entry in folders.entries.where((e) => const {'Downloads', 'Pictures', 'Documents'}.contains(e.key)))
            ListTile(
              leading: const Icon(Icons.folder_outlined),
              title: Text(entry.key),
              selected: remembered == entry.value,
              onTap: () => Navigator.pop(sheet, entry.value),
            ),
          for (final v in volumes)
            ListTile(
              leading: const Icon(Icons.sd_card_outlined),
              title: Text(v.name),
              onTap: () => Navigator.pop(sheet, v.path),
            ),
          ListTile(
            leading: const Icon(Icons.folder_open),
            title: const Text('Choose another folder'),
            onTap: () => Navigator.pop(sheet, '\u0000browse'),
          ),
          ListTile(
            leading: const Icon(Icons.create_new_folder_outlined),
            title: const Text('New folder'),
            onTap: () => Navigator.pop(sheet, '\u0000new'),
          ),
        ],
      ),
    ),
  );
  if (result == null) return null;
  choice = result;
  if (!context.mounted) return null;
  if (choice == '\u0000browse' || choice == '\u0000new') {
    if (!has) {
      await _needAllFiles(context, session);
      return null;
    }
    if (choice == '\u0000browse') {
      choice = await FilePicker.platform.getDirectoryPath();
    } else {
      final base = remembered.isNotEmpty ? remembered : lookit;
      if (!context.mounted) return null;
      final name = await _askFolderName(context);
      if (name == null) return null;
      choice = p.join(base, name);
      try {
        Directory(choice).createSync(recursive: true);
      } catch (_) {
        return null;
      }
    }
  }
  if (choice == null) return null;
  final roots = await session.userRoots();
  final ok = roots.resolve(choice);
  if (ok == null) {
    if (context.mounted) await _needAllFiles(context, session);
    return null;
  }
  await hub.rememberSaveFolder(ok);
  return ok;
}

Future<void> _needAllFiles(BuildContext context, DeskSession session) async {
  final go = await showDialog<bool>(
    context: context,
    builder: (context) => AlertDialog(
      title: const Text('Allow all files'),
      content: const Text('To use other folders, Lookit needs “All files access”. You will go to Android settings to allow it.'),
      actions: [
        TextButton(onPressed: () => Navigator.pop(context, false), child: const Text('Not now')),
        FilledButton(onPressed: () => Navigator.pop(context, true), child: const Text('Open settings')),
      ],
    ),
  );
  if (go == true) await session.hub.storage.openSettings();
}

Future<String?> _askFolderName(BuildContext context) async {
  final controller = TextEditingController();
  final name = await showDialog<String>(
    context: context,
    builder: (context) => AlertDialog(
      title: const Text('New folder'),
      content: TextField(controller: controller, autofocus: true, decoration: const InputDecoration(hintText: 'Name')),
      actions: [
        TextButton(onPressed: () => Navigator.pop(context), child: const Text('Cancel')),
        FilledButton(onPressed: () => Navigator.pop(context, controller.text.trim()), child: const Text('Create')),
      ],
    ),
  );
  controller.dispose();
  if (name == null || name.isEmpty || name.contains('/') || name.contains('\\') || name == '..') return null;
  return name;
}
