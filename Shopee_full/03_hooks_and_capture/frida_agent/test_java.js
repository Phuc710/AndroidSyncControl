import Java from "frida-java-bridge";
send({ available: Java.available });
Java.perform(() => {
    const ActivityThread = Java.use("android.app.ActivityThread");
    send({ pkg: ActivityThread.currentPackageName() });
});

