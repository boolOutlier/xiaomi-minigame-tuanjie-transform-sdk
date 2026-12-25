mergeInto(LibraryManager.library, {
    MiQGameReadAddressableBundles: function (buffer, capacity) {
        var config = typeof GameGlobal !== 'undefined' && GameGlobal.MIQGAME_REMOTE_TEXTURES;
        if (!config || !config.manifest || !Array.isArray(config.manifest.bundles)) {
            return 0;
        }

        var bundles = config.manifest.bundles.filter(function (bundle) {
            return bundle.addressablesUrl;
        });
        if (!bundles.length) {
            return 0;
        }

        var release = { baseUrl: config.baseUrl, bundles: bundles };
        if (Array.isArray(config.manifest.addressablesStartup)) {
            release.addressablesStartup = config.manifest.addressablesStartup.map(function (file) { return file.path; });
        }
        var json = JSON.stringify(release);
        var size = lengthBytesUTF8(json) + 1;
        if (buffer && capacity >= size) {
            stringToUTF8(json, buffer, capacity);
        }
        return size;
    },
});
