# Android device testing

`unity_android_device` runs a project APK on a dedicated Android test device. It can check device identity, install a development APK, start the configured activity, exercise touch gestures and measure recent application UI frame times and memory.

Set `ANDROID_HOME` on the MCP server to a trusted local Android SDK containing Platform Tools and, for installation, a stable version of Build Tools. Enroll the authorized device's exact serial from `adb devices -l` in `ProjectSettings/UnityMCPAndroidDevice.json`. Use a dedicated test device with Android user 0 in the foreground. [Android Debug Bridge](https://developer.android.com/tools/adb)

For wireless debugging, pair from the Android SDK's ADB client and enter the one-time code at its prompt. The phone can advertise a different port for the actual connection. If the device is absent from `adb devices -l`, use the connection address shown on the main wireless debugging screen. Enroll the serial from the connected device entry, including the mDNS suffix when present. Keep the enrollment file private and leave the device unlocked and idle during the run.

```json
{
  "allowDeviceTesting": true,
  "dedicatedDevices": ["emulator-5554"],
  "packageId": "com.studio.arena",
  "activity": "com.unity3d.player.UnityPlayerActivity",
  "apk": {"path":"Builds/Android/Arena.apk","sha256":"<64 lowercase hex characters>"}
}
```

Set the activity to the one exported by your APK. Replace the digest with the SHA-256 of that development build. The `apk` field is optional for projects that only inspect or test an already installed application.

1. Call `{"action":"status","serial":"emulator-5554"}` to see the model, SDK, ABI and installation status. All device commands bind to the transport ID of the enrolled, authorized serial.
2. Call `{"action":"install","serial":"emulator-5554"}`. The server stages a private copy under the selected project, hashes it and checks its package ID and debuggability with AAPT2. Installation targets user 0. A fresh install passes `-R` so Android refuses a replacement even if another install races the package check. An existing development package requires explicit `replace:true` to install with `-r`. [AAPT2 APK inspection](https://developer.android.com/tools/aapt2#dump) [Android package manager flags](https://android.googlesource.com/platform/frameworks/base/+/android11-release/services/core/java/com/android/server/pm/PackageManagerShellCommand.java)
3. Call `{"action":"launch","serial":"emulator-5554"}` to start the configured activity. Wait for the game window before running gestures.
4. Call `test` with a sequence of normalized taps, swipes and waits. A test without steps observes one second of gameplay.

```json
{
  "action":"test",
  "serial":"emulator-5554",
  "maxP95Ms":24,
  "steps":[
    {"type":"tap","x":0.5,"y":0.6},
    {"type":"wait","ms":500},
    {"type":"swipe","x":0.2,"y":0.6,"toX":0.8,"toY":0.6,"ms":350},
    {"type":"wait","ms":1000}
  ]
}
```

Coordinates range from 0.05 to 0.95 across the focused app's verified window bounds. The device checks the focus and geometry before each gesture. A focus switch, permission dialog or unsupported window-dump format stops the test. Android dispatches input at device level, so use the enrolled device exclusively while a test is running. If a disconnect interrupts input or installation, the result records the attempted operation and marks its outcome unknown.

The server reads the verbose window snapshot to obtain focus and frame bounds together. A missing, ambiguous or obscured window stops input. It polls `gfxinfo` during waits and gestures and checks overlap between successive frame histories for each window. If the newest frame still carries an earlier completion timestamp, one extra read checks for the same frame in the same window and statistics epoch. Only the matching completion contributes to the current snapshot.

The report includes the sample and gap counts, coverage reasons, frame-duration percentiles and final package proportional set size (KiB). Each newly observed, unflagged frame counts once. A passing budget requires continuous coverage. An unconfirmed frame, reset, lost overlap, unsupported dump or empty sample leaves the budget inconclusive unless the observed p95 already exceeded the limit. An idle activity or Unity-rendered surface may expose no Android UI frames. Measure Unity render performance with in-game telemetry. [Android performance diagnostics](https://developer.android.com/tools/dumpsys#gfxinfo)

A successful gesture dispatch confirms input delivery to the device. Gameplay assertions require application telemetry. The project-relative evidence file stores the parameters, individual frame durations and results.

## Reproduce the island route

Build the showcase for ARM64 with the Input System enabled, the Asterion scene selected, and Development Build checked. Use a unique package ID and enroll the exported activity from your APK. An Android build requires Android Build Support and the matching SDK, NDK and JDK. If Ninja reports a 260-character path limit on Windows, set a short, writable `GRADLE_USER_HOME` before starting the build Editor.

On the survey screen, swipe left to reset and then tap the center once per leg. Wait for the surveyor to stop between taps. The first three legs collect amber, jade and frost. The fourth takes the surveyor into the gate. A final left swipe should return the inventory to zero and clear the win state. The following input sequence was exercised on an ARM64 development player. Adjust waits for slower devices.

```json
{
  "action":"test","serial":"<enrolled serial>","timeoutMs":52000,
  "steps":[
    {"type":"swipe","x":0.8,"y":0.58,"toX":0.25,"toY":0.58,"ms":410},
    {"type":"wait","ms":650},
    {"type":"tap","x":0.5,"y":0.5},{"type":"wait","ms":1800},
    {"type":"tap","x":0.5,"y":0.5},{"type":"wait","ms":3800},
    {"type":"tap","x":0.5,"y":0.5},{"type":"wait","ms":7350},
    {"type":"tap","x":0.5,"y":0.5},{"type":"wait","ms":6900},
    {"type":"swipe","x":0.8,"y":0.58,"toX":0.25,"toY":0.58,"ms":410},
    {"type":"wait","ms":1400}
  ]
}
```

In the verification build, a test-only component logged changes from `IslandExpedition.State()` and measured `Time.unscaledDeltaTime` in 180-frame windows. Android's `gfxinfo` exposed no UI frames for this surface. A native Android activity was tested separately to verify that the UI frame sampler could enforce a budget.

Restart the MCP server to load this host workflow. APK installation needs a debuggable single APK with the configured package ID.
