allprojects {
    System.getenv("PUDDING_MAVEN_MIRROR")?.let { base ->
        buildscript.repositories {
            maven("$base/google")
            maven("$base/central")
        }
    }
    repositories {
        System.getenv("PUDDING_MAVEN_MIRROR")?.let { base ->
            maven("$base/google")
            maven("$base/central")
        }
        google()
        mavenCentral()
    }
}

val newBuildDir: Directory =
    rootProject.layout.buildDirectory
        .dir("../../build")
        .get()
rootProject.layout.buildDirectory.value(newBuildDir)

subprojects {
    val newSubprojectBuildDir: Directory = newBuildDir.dir(project.name)
    project.layout.buildDirectory.value(newSubprojectBuildDir)
}
subprojects {
    project.evaluationDependsOn(":app")
}

tasks.register<Delete>("clean") {
    delete(rootProject.layout.buildDirectory)
}
