export function createTextureTransport({ createRequest, createImage, getCachePath, cacheImages = () => false }) {
    function downloadBinary(url, signal, saveImage = false) {
        return new Promise((resolve, reject) => {
            const xhr = createRequest();
            // UnityCache wraps assigned callbacks and calls them even after abort.
            // Keep the functions callable, including copies captured by an earlier send.
            let settled = false;
            const finish = (callback, value) => {
                if (settled) return;
                settled = true;
                if (signal) signal.removeEventListener('abort', abort);
                callback(value);
            };
            const abort = () => {
                if (settled) return;
                finish(reject, new Error('Texture request cancelled: ' + url));
                try {
                    xhr.abort();
                } catch (_) {
                    // Some hosts cannot cancel a request that already completed.
                }
            };
            xhr.open('GET', url, true);
            xhr.responseType = 'arraybuffer';
            xhr.setRequestHeader('wechatminigame-skipclean', '1');
            if (saveImage) {
                // UnityCache publishes the local path after onload. A racing cache hit
                // or a non-cacheable URL can complete without firing onsave.
                xhr.onsave = path => finish(resolve, path);
                xhr.onsavefail = () => finish(resolve, '');
                xhr.oncomplete = () => {
                    if (!settled) finish(resolve, getCachePath(url));
                };
            }
            xhr.onload = () => {
                if (settled) return;
                if (xhr.status === 200) {
                    if (!saveImage) finish(resolve, xhr.response);
                } else {
                    const error = new Error('Texture request returned HTTP ' + xhr.status + ': ' + url);
                    error.status = xhr.status;
                    finish(reject, error);
                }
            };
            xhr.onerror = xhr.onabort = xhr.ontimeout = () => {
                finish(reject, new Error('Texture request failed: ' + url));
            };
            if (signal && signal.aborted) {
                abort();
                return;
            }
            if (signal) {
                signal.addEventListener('abort', abort);
            }
            try {
                xhr.send(null);
            } catch (error) {
                finish(reject, error);
            }
        });
    }

    async function loadImage(url, signal) {
        let cached = getCachePath(url);
        if (!cached && cacheImages(url)) {
            cached = await downloadBinary(url, signal, true);
        }
        return new Promise((resolve, reject) => {
            const image = createImage();
            let source = cached || url;
            let settled = false;
            const cleanup = () => {
                settled = true;
                image.onload = image.onerror = null;
                if (signal) {
                    signal.removeEventListener('abort', abort);
                }
            };
            const abort = () => {
                cleanup();
                reject(new Error('Texture image request cancelled: ' + url));
            };
            image.onload = () => {
                cleanup();
                resolve(image);
            };
            image.onerror = () => {
                if (settled) return;
                if (source !== url) {
                    source = url;
                    image.src = url;
                } else {
                    cleanup();
                    reject(new Error('Texture image request failed: ' + url));
                }
            };
            if (signal && signal.aborted) {
                abort();
                return;
            }
            if (signal) {
                signal.addEventListener('abort', abort);
            }
            image.crossOrigin = '';
            image.src = source;
        });
    }

    return { downloadBinary, loadImage };
}
