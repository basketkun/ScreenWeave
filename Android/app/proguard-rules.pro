# The native API uses stable JNI symbol names. Keep this small bridge verbatim.
-keep class local.screenweave.Native { *; }
-keepclasseswithmembernames,includedescriptorclasses class * { native <methods>; }
-keepattributes SourceFile,LineNumberTable
# The optional pointer service is loaded by name in Shizuku's service process.
-keep class local.screenweave.PointerService { *; }
-keep class local.screenweave.IMouseChannel** { *; }

# Native Storage Access Framework callbacks are looked up by name.
-keep class local.screenweave.DocumentBatch { *; }
