#!/bin/sh
# Run this on the office Mac. Windows cannot compile iOS.
set -e
cd "$(dirname "$0")"
if ! command -v flutter >/dev/null 2>&1; then
  echo "Install Flutter, then Xcode from the App Store."
  echo "https://docs.flutter.dev/get-started/install/macos"
  exit 1
fi
flutter create . --project-name lookit --org com.decimaltech.lookit --platforms=ios,android,web,macos,windows
flutter pub get
echo "Simulator:  flutter run"
echo "This Mac:   flutter run -d macos"
echo "iPhone:     plug in, trust, flutter devices, flutter run"
