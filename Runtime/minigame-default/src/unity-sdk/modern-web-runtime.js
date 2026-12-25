function getSystemInfo(module, systemInfo) {
    const platform = (systemInfo.platform || '').toLowerCase();
    return {
        browser: 'MiQGame',
        browserVersion: '',
        gpu: systemInfo.gpu || '',
        os: platform === 'android' ? 'Android' : platform === 'ios' ? 'iPhoneOS' : systemInfo.platform || '',
        osVersion: (systemInfo.system || '').replace(/^(Android|iOS)\s+/i, ''),
        width: systemInfo.screenWidth || module.canvas.width,
        height: systemInfo.screenHeight || module.canvas.height,
        mobile: platform === 'android' || platform === 'ios',
        hasWebGL: 2,
        hasWebGPU: false,
        hasCursorLock: false,
        hasFullscreen: false,
    };
}

export function prepareModernWebRuntime(unityNamespace, module, fs, idbfs, mainLoop, systemInfo) {
    unityNamespace.Module = module;
    unityNamespace.IDBFS = idbfs;
    unityNamespace.Browser = unityNamespace.Browser || {};
    unityNamespace.Browser.mainLoop = mainLoop;
    module.deinitializers = module.deinitializers || [];
    module.SystemInfo = module.SystemInfo || getSystemInfo(module, systemInfo || {});

    const pending = [];
    // The loader delivers its first package synchronously. Emscripten 4 creates
    // its Wasm memory asynchronously, so defer only writes that use that memory.
    const earlyFs = Object.create(fs);
    for (const method of ['createPath', 'createDataFile']) {
        earlyFs[method] = (...args) => pending.push([method, args]);
    }
    unityNamespace.FS = earlyFs;

    const preload = 'wasm-preloadAssets';
    module.addRunDependency(preload);
    const removeDependency = module.removeRunDependency;
    let receivedAssets = false;
    module.removeRunDependency = function (name) {
        if (name === preload) {
            receivedAssets = true;
        } else {
            removeDependency.call(module, name);
        }
    };
    module.postRun = [].concat(module.postRun || [], () => module.calledMainCb?.());

    return () => {
        unityNamespace.FS = fs;
        for (const [method, args] of pending) {
            fs[method](...args);
        }
        module.removeRunDependency = removeDependency;
        if (receivedAssets) {
            removeDependency.call(module, preload);
        }
        module.wasmInstantiated?.();
    };
}
