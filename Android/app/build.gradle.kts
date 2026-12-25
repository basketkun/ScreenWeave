plugins {
    id("com.android.application")
    id("org.jetbrains.kotlin.plugin.compose")
}
// Keep the phone/tablet build and its existing Gradle tasks unchanged by default.
val television = providers.gradleProperty("screenweaveTV").orNull == "true"
android {
    namespace = "local.screenweave"
    compileSdk { version = release(37) { minorApiLevel = 1 } }
    defaultConfig {
        applicationId = "local.screenweave"
        minSdk = if (television) 24 else 28
        targetSdk = 36
        versionCode = 22
        versionName = "0.3.5"
        buildConfigField("boolean", "TELEVISION", television.toString())
        manifestPlaceholders["television"] = television.toString()
        manifestPlaceholders["needsTouch"] = (!television).toString()
        ndk {
            abiFilters += "arm64-v8a"
            if (television) abiFilters += "armeabi-v7a"
        }
    }
    buildFeatures { compose = true; aidl = true; buildConfig = true }
    compileOptions {
        sourceCompatibility = JavaVersion.VERSION_17
        targetCompatibility = JavaVersion.VERSION_17
    }
    buildTypes {
        release {
            isMinifyEnabled = true
            isShrinkResources = true
            proguardFiles(getDefaultProguardFile("proguard-android-optimize.txt"), "proguard-rules.pro")
            signingConfig = signingConfigs.getByName("debug")
        }
    }
}

abstract class CopyAttribution : DefaultTask() {
    @get:InputFile abstract val notice: RegularFileProperty
    @get:OutputDirectory abstract val output: DirectoryProperty
    @TaskAction fun copyNotice() {
        val source = notice.get().asFile
        source.copyTo(output.file(source.name).get().asFile, overwrite = true)
    }
}
androidComponents.onVariants { variant ->
    val task = tasks.register<CopyAttribution>("copy${variant.name}Attribution") {
        notice.set(rootProject.layout.projectDirectory.file("../docs/THIRD-PARTY-LICENSES.txt"))
    }
    variant.sources.assets?.addGeneratedSourceDirectory(task, CopyAttribution::output)
}

dependencies {
    testImplementation("junit:junit:4.13.2")
    implementation("dev.rikka.shizuku:api:13.1.5")
    implementation("dev.rikka.shizuku:provider:13.1.5")
    implementation("androidx.activity:activity-compose:1.13.0")
    implementation("androidx.compose.ui:ui:1.13.0-rc01")
    implementation("androidx.compose.foundation:foundation:1.13.0-rc01")
    implementation("androidx.compose.material3:material3:1.5.0-rc01")
    implementation("androidx.core:core-ktx:1.19.0")
    implementation("androidx.documentfile:documentfile:1.1.0")
}

// Align transitive AndroidX/Kotlin modules with the Compose release in use.
configurations.configureEach {
    resolutionStrategy.eachDependency {
        when (requested.group) {
            "androidx.lifecycle" -> useVersion("2.11.0")
            "androidx.navigationevent" -> useVersion("1.1.1")
            "androidx.graphics" -> if (requested.name.startsWith("graphics-shapes")) useVersion("1.1.0")
            "androidx.compose.material" -> if (requested.name.startsWith("material-ripple")) useVersion("1.13.0-rc01")
            "org.jetbrains.kotlinx" -> if (requested.name.startsWith("kotlinx-coroutines") || requested.name.startsWith("kotlinx-serialization")) useVersion("1.11.0")
        }
    }
}
