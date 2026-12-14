/*
 * ideviceaccessibility - turns accessibility switches on the device on or off
 * over the lockdown domain com.apple.Accessibility (what old iTunes did under
 * "Configure Accessibility"). VoiceOver key: VoiceOverTouchEnabledByiTunes.
 *
 * Usage: ideviceaccessibility -u UDID on|off [-k Key]
 *        ideviceaccessibility -u UDID get [-k Key]   -> prints "1" or "0"
 *
 * Fix (v2.1): lockdownd_set_value() takes ownership of the value and frees it.
 * The old code freed it a second time, so the tool crashed right AFTER the
 * switch had already been applied - the phone changed VoiceOver, but the app saw
 * a crash exit code and reported "Could not change VoiceOver".
 *
 * Part of Ultra iDevice (Demir Ajvazi), GPL-3.0. Uses libimobiledevice (LGPL).
 */
#include <stdio.h>
#include <string.h>
#include <libimobiledevice/libimobiledevice.h>
#include <libimobiledevice/lockdown.h>
#include <plist/plist.h>

int main(int argc, char **argv)
{
    const char *udid = NULL;
    const char *key = "VoiceOverTouchEnabledByiTunes";
    int onoff = 1, get = 0;
    for (int i = 1; i < argc; i++) {
        if (!strcmp(argv[i], "-u") && i + 1 < argc) udid = argv[++i];
        else if (!strcmp(argv[i], "-k") && i + 1 < argc) key = argv[++i];
        else if (!strcmp(argv[i], "on")) onoff = 1;
        else if (!strcmp(argv[i], "off")) onoff = 0;
        else if (!strcmp(argv[i], "get")) get = 1;
    }

    idevice_t dev = NULL;
    if (idevice_new(&dev, udid) != IDEVICE_E_SUCCESS || !dev) {
        fprintf(stderr, "ERROR: device not found\n");
        return 2;
    }
    lockdownd_client_t cli = NULL;
    if (lockdownd_client_new_with_handshake(dev, &cli, "UltraIDevice") != LOCKDOWN_E_SUCCESS) {
        fprintf(stderr, "ERROR: lockdown handshake failed (device may need Trust/pairing)\n");
        idevice_free(dev);
        return 3;
    }

    int rc = 0;
    if (get) {
        plist_t v = NULL;
        if (lockdownd_get_value(cli, "com.apple.Accessibility", key, &v) == LOCKDOWN_E_SUCCESS && v
            && plist_get_node_type(v) == PLIST_BOOLEAN) {
            uint8_t b = 0;
            plist_get_bool_val(v, &b);
            printf("%d\n", b ? 1 : 0);
        } else {
            fprintf(stderr, "ERROR: could not read %s\n", key);
            rc = 4;
        }
        if (v) plist_free(v);
    } else {
        /* The value is handed over to lockdownd_set_value, which frees it. */
        lockdownd_error_t e = lockdownd_set_value(cli, "com.apple.Accessibility", key, plist_new_bool(onoff));
        if (e != LOCKDOWN_E_SUCCESS) {
            fprintf(stderr, "ERROR: set_value failed (%d)\n", (int)e);
            rc = 4;
        } else {
            printf("OK: %s = %d\n", key, onoff);
        }
    }

    lockdownd_client_free(cli);
    idevice_free(dev);
    fflush(stdout);
    fflush(stderr);
    return rc;
}
