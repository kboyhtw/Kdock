import 'dart:io';

import 'package:path/path.dart' as p;

import 'contacts.dart' show FileScope;

/// A place the other device may see: "Lookit", "Phone storage", an SD card.
class DriveRoot {
  const DriveRoot(this.name, this.path, {this.removable = false});
  final String name;
  final String path;
  final bool removable;
}

/// Resolves a path with links followed. Null when it cannot be trusted:
/// a ".." part, a NUL, an empty path, a broken link.
String? canonicalPath(String path) {
  if (path.isEmpty || path.contains('\u0000')) return null;
  final parts = path.split(RegExp(r'[\\/]'));
  if (parts.contains('..')) return null;
  var norm = p.normalize(p.absolute(path));
  // find the longest part that exists, resolve its links, put the rest back
  final rest = <String>[];
  var head = norm;
  while (true) {
    final type = FileSystemEntity.typeSync(head, followLinks: false);
    if (type != FileSystemEntityType.notFound) break;
    final parent = p.dirname(head);
    if (parent == head) return null;
    rest.insert(0, p.basename(head));
    head = parent;
  }
  String resolved;
  try {
    resolved = FileSystemEntity.isDirectorySync(head)
        ? Directory(head).resolveSymbolicLinksSync()
        : File(head).resolveSymbolicLinksSync();
  } catch (_) {
    return null;
  }
  return rest.isEmpty ? resolved : p.joinAll([resolved, ...rest]);
}

bool _within(String root, String path) => p.equals(root, path) || p.isWithin(root, path);

/// Android shared storage ignores letter case ("Android/DATA" is "Android/data"), so the
/// checks that protect something compare without case. Matching a real root stays exact.
bool pathWithinCi(String root, String path) => _within(root.toLowerCase(), path.toLowerCase());

/// The places one device may reach. Everything a peer names goes through [resolve].
class FileRoots {
  FileRoots(this.roots, {this.hidden = const []});

  final List<DriveRoot> roots;

  /// Folders that are never reachable (inside a root): Android/data, Android/obb.
  final List<String> hidden;

  /// Builds the roots for a scope. [storage] are the phone volumes, used only when [scope] is storage.
  static FileRoots build({
    required String lookit,
    required FileScope scope,
    required bool permission,
    List<DriveRoot> storage = const [],
    String lookitName = 'Lookit',
  }) {
    final list = <DriveRoot>[DriveRoot(lookitName, lookit)];
    final hidden = <String>[];
    if (scope == FileScope.storage && permission) {
      for (final v in storage) {
        if (!Directory(v.path).existsSync()) continue;
        list.add(v);
        hidden
          ..add(p.join(v.path, 'Android', 'data'))
          ..add(p.join(v.path, 'Android', 'obb'));
      }
    }
    return FileRoots(list, hidden: hidden);
  }

  /// The canonical path when [path] lies inside an allowed root and outside hidden folders.
  String? resolve(String path) {
    final c = canonicalPath(path);
    if (c == null) return null;
    if (isHidden(c)) return null;
    for (final r in roots) {
      final rc = canonicalPath(r.path);
      if (rc != null && _within(rc, c)) return c;
    }
    return null;
  }

  /// True when [canonical] is, or lies inside, a hidden folder. Case does not matter.
  bool isHidden(String canonical) {
    for (final h in hidden) {
      final hc = canonicalPath(h) ?? h;
      if (pathWithinCi(hc, canonical)) return true;
    }
    return false;
  }

  /// True when a hidden folder lies inside [canonical]: deleting or moving it would take
  /// Android/data with it.
  bool coversHidden(String canonical) {
    for (final h in hidden) {
      final hc = canonicalPath(h) ?? h;
      if (pathWithinCi(canonical, hc)) return true;
    }
    return false;
  }

  bool isRoot(String canonical) {
    for (final r in roots) {
      final rc = canonicalPath(r.path);
      if (rc != null && pathWithinCi(canonical, rc) && pathWithinCi(rc, canonical)) return true;
    }
    return false;
  }

  /// True when [canonical] is a root or contains one (so deleting it would remove a root).
  bool coversRoot(String canonical) {
    for (final r in roots) {
      final rc = canonicalPath(r.path);
      if (rc != null && pathWithinCi(canonical, rc)) return true;
    }
    return false;
  }
}
