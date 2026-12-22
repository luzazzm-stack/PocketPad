import java.util.Properties

plugins {
    id("com.android.application")
    id("org.jetbrains.kotlin.android")
    id("org.jetbrains.kotlin.plugin.compose")
}

// The signing key lives outside the repo (public repo: a committed key lets anyone sign a fake update).
// POCKETPAD_SIGNING = path of a properties file with storeFile (relative to it), storePassword, keyAlias, keyPassword.
// Without it, builds are signed with this machine's own debug key and can't update an installed release.
val signingFile = file(System.getenv("POCKETPAD_SIGNING") ?: "${System.getProperty("user.home")}/.local/secrets/android-signing/pocketpad.properties")
val signingProps = Properties().apply { if (signingFile.exists()) signingFile.inputStream().use { load(it) } }

android {
    namespace = "com.pocketpad.app"
    compileSdk = 35

    defaultConfig {
        applicationId = "com.pocketpad.app"
        minSdk = 23 // Android 6.0
        targetSdk = 35
        versionCode = 11
        versionName = "0.7.2"
    }

    signingConfigs {
        if (signingFile.exists()) create("release") {
            storeFile = signingFile.resolveSibling(signingProps.getProperty("storeFile"))
            storePassword = signingProps.getProperty("storePassword")
            keyAlias = signingProps.getProperty("keyAlias")
            keyPassword = signingProps.getProperty("keyPassword")
        }
    }

    buildTypes {
        release {
            isMinifyEnabled = true
            proguardFiles(getDefaultProguardFile("proguard-android-optimize.txt"), "proguard-rules.pro")
            signingConfigs.findByName("release")?.let { signingConfig = it }
        }
        debug {
            // Same key as release, so a development build installs straight over
            // a released one instead of demanding an uninstall.
            signingConfigs.findByName("release")?.let { signingConfig = it }
        }
    }
    compileOptions {
        sourceCompatibility = JavaVersion.VERSION_17
        targetCompatibility = JavaVersion.VERSION_17
        // Backports java.util APIs (AtomicReference.getAndUpdate etc.) to Android 6/7.
        isCoreLibraryDesugaringEnabled = true
    }
    kotlinOptions {
        jvmTarget = "17"
    }
    buildFeatures {
        compose = true
    }
}

// Keep the in-app help in sync with the single source at docs/manual.html.
val copyManual = tasks.register<Copy>("copyManual") {
    from(rootProject.projectDir.resolve("../docs/manual.html"))
    into(projectDir.resolve("src/main/assets"))
}
tasks.named("preBuild") { dependsOn(copyManual) }

dependencies {
    val composeBom = platform("androidx.compose:compose-bom:2024.09.02")
    implementation(composeBom)
    implementation("androidx.core:core-ktx:1.13.1")
    implementation("androidx.activity:activity-compose:1.9.2")
    implementation("androidx.compose.ui:ui")
    implementation("androidx.compose.foundation:foundation")
    implementation("androidx.compose.material3:material3")
    implementation("androidx.lifecycle:lifecycle-runtime-ktx:2.8.6")
    implementation("org.jetbrains.kotlinx:kotlinx-coroutines-android:1.8.1")
    implementation("com.journeyapps:zxing-android-embedded:4.3.0") // QR pairing scanner
    coreLibraryDesugaring("com.android.tools:desugar_jdk_libs:2.0.4")

    testImplementation("junit:junit:4.13.2")
    // The android.jar used by unit tests stubs org.json — every method throws
    // "not mocked". PadLayout stores its blob as JSON, so its tests need the
    // real implementation on the test classpath.
    testImplementation("org.json:json:20240303")
    // PadConnectionTest runs the real sender against loopback sockets.
    testImplementation("org.jetbrains.kotlinx:kotlinx-coroutines-test:1.8.1")
}
