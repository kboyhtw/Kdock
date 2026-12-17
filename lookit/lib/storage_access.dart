import 'dart:async';
import 'dart:io';

import 'package:flutter/services.dart';

import 'file_roots.dart';

/// The phone's storage: the "All files access" permission, volumes, media scan, free space.
/// Tests replace it.
abstract class StorageAccess {
  /// Is the Android permission granted right now? Asked before every file operation.
  Future<bool> hasAllFiles();

  /// Opens the system screen. The result is read again with [hasAllFiles] on resume.
  Future<void> openSettings();

  /// The shared storage and each readable SD card or USB volume.
  Future<List<DriveRoot>> volumes();

  /// Tell the gallery and music apps about a new file.
  Future<void> scan(String path);

  /// Free bytes on the volume of [path]; null when unknown.
  Future<int?> freeSpace(String path);

  /// Well known folders for "Save to": Downloads, Pictures, Documents.
  Future<Map<String, String>> publicFolders();
}

/// No storage permission and no volumes: the Lookit folder only.
class NoStorageAccess implements StorageAccess {
  const NoStorageAccess();
  @override
  Future<bool> hasAllFiles() async => false;
  @override
  Future<void> openSettings() async {}
  @override
  Future<List<DriveRoot>> volumes() async => const [];
  @override
  Future<void> scan(String path) async {}
  @override
  Future<int?> freeSpace(String path) async => null;
  @override
  Future<Map<String, String>> publicFolders() async => const {};
}

class AndroidStorageAccess implements StorageAccess {
  const AndroidStorageAccess();
  static const MethodChannel _channel = MethodChannel('lookit/storage');

  @override
  Future<bool> hasAllFiles() async {
    try {
      return await _channel.invokeMethod<bool>('hasAllFiles') ?? false;
    } catch (_) {
      return false;
    }
  }

  @override
  Future<void> openSettings() async {
    try {
      await _channel.invokeMethod<void>('openSettings');
    } catch (_) {}
  }

  @override
  Future<List<DriveRoot>> volumes() async {
    try {
      final list = await _channel.invokeMethod<List<Object?>>('volumes') ?? const [];
      final out = <DriveRoot>[];
      for (final item in list) {
        if (item is! Map) continue;
        final path = '${item['path']}';
        if (path.isEmpty) continue;
        out.add(DriveRoot('${item['name']}', path, removable: item['removable'] == true));
      }
      return out;
    } catch (_) {
      return const [];
    }
  }

  @override
  Future<void> scan(String path) async {
    try {
      await _channel.invokeMethod<void>('scan', {'path': path});
    } catch (_) {}
  }

  @override
  Future<int?> freeSpace(String path) async {
    try {
      return (await _channel.invokeMethod<num>('free', {'path': path}))?.toInt();
    } catch (_) {
      return null;
    }
  }

  @override
  Future<Map<String, String>> publicFolders() async {
    try {
      final map = await _channel.invokeMethod<Map<Object?, Object?>>('folders') ?? const {};
      return {for (final e in map.entries) '${e.key}': '${e.value}'};
    } catch (_) {
      return const {};
    }
  }
}

StorageAccess defaultStorage() => Platform.isAndroid ? const AndroidStorageAccess() : const NoStorageAccess();
