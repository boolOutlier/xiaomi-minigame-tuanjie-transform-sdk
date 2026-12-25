const ETC1_RGB = 0x8d64;
const ETC2_RGB = 0x9274;
const ETC2_SRGB = 0x9275;
const MARKER_HEADER = [0x4d, 0x48, 0x54, 0x58, 1]; // MHTX v1
const ID_LENGTH = 32;
const DEFAULT_ASTC_BLOCK_SIZE = 8;
const SUPPORTED_ASTC_BLOCK_SIZES = [4, 5, 6, 8];
const BLOCK_VARIANTS = [
    {
        name: 'etc2',
        extension: 'WEBGL_compressed_texture_etc',
        format: 'COMPRESSED_RGBA8_ETC2_EAC',
        srgbFormat: 'COMPRESSED_SRGB8_ALPHA8_ETC2_EAC',
    },
    {
        name: 'dxt',
        extension: 'WEBGL_compressed_texture_s3tc',
        format: 'COMPRESSED_RGBA_S3TC_DXT5_EXT',
        srgbExtension: 'WEBGL_compressed_texture_s3tc_srgb',
        srgbFormat: 'COMPRESSED_SRGB_ALPHA_S3TC_DXT5_EXT',
    },
];

function isMarkerFormat(format) {
    return format === ETC2_RGB || format === ETC2_SRGB;
}

function usesRgbaPlaceholder(width, height) {
    return width % 4 !== 0 || height % 4 !== 0;
}

function blockBytes(width, height, block, bytesPerBlock) {
    return Math.ceil(width / block) * Math.ceil(height / block) * bytesPerBlock;
}

function mipDimension(size, level) {
    return Math.max(1, Math.floor(size / 2 ** level));
}

function isPowerOfTwo(size) {
    return (size & (size - 1)) === 0;
}

function markerId(heap, pointer, byteLength) {
    const start = pointer >>> 0;
    const length = MARKER_HEADER.length + ID_LENGTH;
    if (!start || byteLength < length || start + length > heap.length) {
        return null;
    }
    for (let i = 0; i < MARKER_HEADER.length; i++) {
        if (heap[start + i] !== MARKER_HEADER[i]) {
            return null;
        }
    }
    let id = '';
    for (let i = start + MARKER_HEADER.length; i < start + length; i++) {
        const byte = heap[i];
        if (!(byte >= 48 && byte <= 57) && !(byte >= 97 && byte <= 102)) {
            return null;
        }
        id += String.fromCharCode(byte);
    }
    return id;
}

function matchesMipMarker(heap, pointer, byteLength, level, width, height, job, rgba) {
    const start = pointer >>> 0;
    const expected = rgba ? width * height * 4 : blockBytes(width, height, 4, 8);
    if (!job || job.rgba !== rgba || !start || level >= job.levels.length ||
        job.levels[level].width !== width || job.levels[level].height !== height ||
        byteLength !== expected || start + byteLength > heap.length ||
        heap[start] !== 0x4d || heap[start + 1] !== 0x48 ||
        heap[start + 2] !== 0x4c || heap[start + 3] !== job.baseLevel + level) {
        return false;
    }
    for (let i = 0; i < Math.min(4, byteLength - 4); i++) {
        if (heap[start + 4 + i] !== job.id.charCodeAt(i)) {
            return false;
        }
    }
    return true;
}

function astcBlocks(data, entry) {
    const bytes = new Uint8Array(data);
    const blockSize = entry.astcBlockSize;
    if (bytes.length !== entry.astcBytes) {
        throw new Error('Invalid ASTC length for ' + entry.id);
    }

    let offset = 0;
    const dimension = start => bytes[start] | bytes[start + 1] << 8 | bytes[start + 2] << 16;
    return entry.levels.map(({ width, height }) => {
        const start = offset;
        if (bytes[start] !== 0x13 || bytes[start + 1] !== 0xab || bytes[start + 2] !== 0xa1 || bytes[start + 3] !== 0x5c ||
            bytes[start + 4] !== blockSize || bytes[start + 5] !== blockSize || bytes[start + 6] !== 1 ||
            dimension(start + 7) !== width || dimension(start + 10) !== height || dimension(start + 13) !== 1) {
            throw new Error('Invalid ASTC mip data for ' + entry.id);
        }

        offset += 16 + blockBytes(width, height, blockSize, 16);
        return bytes.subarray(start + 16, offset);
    });
}

function getManifestEntries(manifest) {
    if (!manifest || manifest.version !== 1 || !Array.isArray(manifest.textures)) {
        throw new Error('Unsupported MiQGame texture manifest');
    }
    const entries = new Map();
    for (const entry of manifest.textures) {
        const { id, width, height, astcUrl, pngUrl, astcBytes } = entry;
        const widthKey = Math.ceil(width / 4) * 4;
        const astcBlockSize = entry.astcBlockSize ?? DEFAULT_ASTC_BLOCK_SIZE;
        const mipCount = entry.mipCount ?? 1;
        const srgb = entry.srgb ?? false;
        if (typeof srgb !== 'boolean' || !/^[0-9a-f]{32}$/.test(id) || !Number.isInteger(width) || width <= 0 ||
            !Number.isInteger(height) || height <= 0 || !Number.isInteger(mipCount) || mipCount <= 0 ||
            mipCount > Math.floor(Math.log2(Math.max(width, height))) + 1 ||
            astcUrl !== `Assets/Textures/astc/${widthKey}/${id}.txt` ||
            pngUrl !== `Assets/Textures/png/${widthKey}/${id}.png` ||
            !SUPPORTED_ASTC_BLOCK_SIZES.includes(astcBlockSize)) {
            throw new Error('Invalid MiQGame texture manifest entry ' + id);
        }
        const levels = Array.from({ length: mipCount }, (_, level) => ({
            width: mipDimension(width, level),
            height: mipDimension(height, level),
        }));
        const astcLength = levels.reduce((total, dim) => total + 16 + blockBytes(dim.width, dim.height, astcBlockSize, 16), 0);
        if (astcBytes !== astcLength) {
            throw new Error('Invalid ASTC size for ' + id);
        }
        const blockLength = levels.reduce((total, dim) => total + blockBytes(dim.width, dim.height, 4, 16), 0);
        for (const { name } of BLOCK_VARIANTS) {
            const url = entry[name + 'Url'];
            const bytes = entry[name + 'Bytes'];
            if (!url && !bytes) {
                continue;
            }
            if (width % 4 !== 0 || height % 4 !== 0 || bytes !== blockLength ||
                url !== `Assets/Textures/${name}/${widthKey}/${id}.txt`) {
                throw new Error('Invalid MiQGame texture manifest entry ' + id + ' for ' + name);
            }
        }
        const first = entries.get(id);
        if (first && (first.width !== width || first.height !== height ||
            first.astcBlockSize !== astcBlockSize || first.srgb !== srgb || first.levels.length !== mipCount)) {
            throw new Error('Conflicting metadata for texture ' + id);
        }
        entries.set(id, { ...entry, astcBlockSize, srgb, levels, missing: null });
    }
    return entries;
}

export function createTextureUpload({ manifest, baseUrl, downloadBinary, loadImage, requestTimeoutMs = 12000, now = Date.now }) {
    const entries = getManifestEntries(manifest);
    // Unity can begin an upload at a lower mip when a quality limit is active.
    // Use the full ID at the start of the contiguous chain, never the short MHL prefix alone.
    const mipOffsets = new Map();
    const rgbaSizes = new Set();
    for (const entry of entries.values()) {
        if (entry.levels.length < 2) continue;
        const rgba = usesRgbaPlaceholder(entry.width, entry.height);
        let offset = 0;
        for (const [level, { width, height }] of entry.levels.entries()) {
            if (level > 0) {
                const key = [rgba, level, width, height].join('/');
                if (!mipOffsets.has(key)) mipOffsets.set(key, new Set());
                mipOffsets.get(key).add(offset);
                if (rgba) rgbaSizes.add(width + '/' + height);
            }
            offset += rgba ? width * height * 4 : blockBytes(width, height, 4, 8);
        }
    }

    function reducedMarker(heap, pointer, size, width, height, rgba) {
        const start = pointer >>> 0;
        if (!start || size < 4 || start + size > heap.length ||
            heap[start] !== 0x4d || heap[start + 1] !== 0x48 || heap[start + 2] !== 0x4c) return null;

        const level = heap[start + 3];
        const offsets = mipOffsets.get([rgba, level, width, height].join('/'));
        if (!offsets) return null;
        for (const offset of offsets) {
            if (start <= offset) continue;
            const id = markerId(heap, start - offset, offset);
            const entry = entries.get(id);
            if (!entry || usesRgbaPlaceholder(entry.width, entry.height) !== rgba) continue;
            const chain = { id, rgba, levels: entry.levels, baseLevel: 0 };
            if (matchesMipMarker(heap, start, size, level, width, height, chain, rgba)) {
                return { id, level };
            }
        }
        return null;
    }

    const contexts = new WeakMap();
    const downloads = new Map();
    // Several bundles can own distinct GL objects for one manifest ID.
    const jobsById = new Map();

    function contextState(gl) {
        let state = contexts.get(gl);
        if (!state) {
            state = {
                unit: gl.getParameter(gl.ACTIVE_TEXTURE), bound: new Map(), storage: new Map(),
                allocated: new WeakMap(), jobs: new Map(),
            };
            contexts.set(gl, state);
            if (gl.canvas && typeof gl.canvas.addEventListener === 'function') {
                gl.canvas.addEventListener('webglcontextlost', () => {
                    for (const texture of state.jobs.keys()) {
                        cancel(state, texture, 'WebGL context lost');
                    }
                    state.storage.clear();
                    state.allocated = new WeakMap();
                    state.bound.clear();
                });
            }
        }
        return state;
    }

    function currentTexture(gl, state) {
        return state && state.bound.get(state.unit);
    }

    function cancel(state, texture, reason) {
        const job = state.jobs.get(texture);
        if (!job) {
            return;
        }
        state.jobs.delete(texture);
        const jobs = jobsById.get(job.id);
        jobs.splice(jobs.indexOf(job), 1);
        if (!jobs.length) jobsById.delete(job.id);
        job.reject(new Error(reason));
    }

    function withBinding(gl, texture, action) {
        // The host can return a fresh JS wrapper from getParameter. Only use it
        // to restore the native binding, not as the identity of this texture.
        const previous = gl.getParameter(gl.TEXTURE_BINDING_2D);
        gl.bindTexture(gl.TEXTURE_2D, texture);
        try {
            return action();
        } finally {
            gl.bindTexture(gl.TEXTURE_2D, previous);
        }
    }

    function allocateStorage(gl, state, texture, args) {
        gl.texStorage2D(...args);
        state.allocated.set(texture, args);
    }

    function flushTexture(gl) {
        const state = contexts.get(gl);
        if (!state || !state.storage.size) {
            return;
        }
        const texture = currentTexture(gl, state);
        const args = state.storage.get(texture);
        if (args) {
            state.storage.delete(texture);
            allocateStorage(gl, state, texture, args);
        }
    }

    function flushStorage(gl, attachment) {
        const state = contexts.get(gl);
        if (!state || !state.storage.size) {
            return;
        }
        // Draws can sample any bound unit. A framebuffer call names one specific object.
        for (const texture of attachment === undefined ? state.bound.values() : [attachment]) {
            const args = state.storage.get(texture);
            if (!args) continue;
            if (gl.isContextLost()) {
                state.storage.clear();
                return;
            }
            state.storage.delete(texture);
            if (texture === currentTexture(gl, state)) {
                allocateStorage(gl, state, texture, args);
            } else {
                withBinding(gl, texture, () => allocateStorage(gl, state, texture, args));
            }
        }
    }

    // A draw or parameter query can commit ETC2 RGB before MHTX arrives. Its storage
    // cannot be redefined. Only replace an SDK-owned compressed texture whose handle
    // still refers to it. Renderable RGBA attachments keep their original object.
    function replaceMarkerStorage(gl, state, texture, textures) {
        const name = texture.name;
        if (!textures || !name || textures[name] !== texture || gl.isContextLost()) return texture;
        const target = gl.TEXTURE_2D;
        const anisotropy = gl.getExtension('EXT_texture_filter_anisotropic');
        const parameters = [
            gl.TEXTURE_MIN_FILTER, gl.TEXTURE_MAG_FILTER, gl.TEXTURE_WRAP_S, gl.TEXTURE_WRAP_T,
            gl.TEXTURE_WRAP_R, gl.TEXTURE_BASE_LEVEL, gl.TEXTURE_MAX_LEVEL,
            gl.TEXTURE_COMPARE_MODE, gl.TEXTURE_COMPARE_FUNC, gl.TEXTURE_MIN_LOD, gl.TEXTURE_MAX_LOD,
            anisotropy && anisotropy.TEXTURE_MAX_ANISOTROPY_EXT,
        ].filter(key => key != null).map(key => [key, gl.getTexParameter(target, key)]);
        const fresh = gl.createTexture();
        if (!fresh) return texture;
        const units = [];
        try {
            fresh.name = name;
            gl.bindTexture(target, fresh);
            for (const [key, value] of parameters) {
                if (value == null) continue;
                if (key === gl.TEXTURE_MIN_LOD || key === gl.TEXTURE_MAX_LOD ||
                    (anisotropy && key === anisotropy.TEXTURE_MAX_ANISOTROPY_EXT)) {
                    gl.texParameterf(target, key, value);
                } else {
                    gl.texParameteri(target, key, value);
                }
            }
            for (const [unit, bound] of state.bound) {
                if (bound !== texture || unit === state.unit) continue;
                units.push(unit);
                gl.activeTexture(unit);
                gl.bindTexture(target, fresh);
            }
            if (units.length) gl.activeTexture(state.unit);
            textures[name] = fresh;
        } catch (error) {
            for (const unit of units) {
                gl.activeTexture(unit);
                gl.bindTexture(target, texture);
            }
            if (units.length) gl.activeTexture(state.unit);
            gl.bindTexture(target, texture);
            gl.deleteTexture(fresh);
            throw error;
        }
        state.bound.set(state.unit, fresh);
        for (const unit of units) state.bound.set(unit, fresh);
        state.allocated.delete(texture);
        gl.deleteTexture(texture);
        return fresh;
    }

    function requestController() {
        if (typeof AbortController === 'function') return new AbortController();
        // Mini-game hosts may lack AbortController. A request has one active
        // transport at a time (XHR, then optionally image decoding).
        let listener;
        const signal = {
            aborted: false,
            addEventListener(type, fn) { if (type === 'abort') listener = fn; },
            removeEventListener(type, fn) { if (type === 'abort' && listener === fn) listener = null; },
        };
        return {
            signal,
            abort() {
                signal.aborted = true;
                if (listener) listener();
            },
        };
    }

    function request(url, download) {
        let timer;
        const controller = requestController();
        const timeout = new Promise((_, reject) => {
            timer = setTimeout(() => {
                reject(new Error('Texture request timed out: ' + url));
                controller.abort();
            }, requestTimeoutMs);
        });
        return Promise.race([Promise.resolve().then(() => download(url, controller.signal)), timeout])
            .finally(() => clearTimeout(timer));
    }

    function sharedVariant(base, entry, format, baseLevel, levels) {
        const url = base + '/' + entry[format + 'Url'];
        const key = format === 'png' ? url + '#' + baseLevel + '/' + levels.length : url;
        let result = downloads.get(key);
        if (!result) {
            if (format === 'png') {
                const prefix = url.slice(0, -4);
                result = Promise.all(levels.map(({ width, height }, index) => {
                    const level = baseLevel + index;
                    const mipUrl = level === 0 ? url : `${prefix}-mip-${level}.png`;
                    return request(mipUrl, loadImage).then(data => {
                        if (!data || data.width !== width || data.height !== height) {
                            throw new Error('Invalid PNG dimensions for ' + mipUrl);
                        }
                        return data;
                    });
                }));
            } else {
                result = request(url, downloadBinary).then(data => {
                    if (format === 'astc') {
                        return astcBlocks(data, entry);
                    }
                    const bytes = new Uint8Array(data);
                    if (bytes.length !== entry[format + 'Bytes']) {
                        throw new Error('Invalid ' + format + ' data for ' + entry.id);
                    }

                    let offset = 0;
                    return entry.levels.map(({ width, height }) => {
                        const start = offset;
                        offset += blockBytes(width, height, 4, 16);
                        return bytes.subarray(start, offset);
                    });
                });
            }
            result = result.finally(() => downloads.delete(key));
            downloads.set(key, result);
        }
        return result;
    }

    function uploadPng(gl, level, image, immutableStorage) {
        const flip = gl.getParameter(gl.UNPACK_FLIP_Y_WEBGL);
        const premultiply = gl.getParameter(gl.UNPACK_PREMULTIPLY_ALPHA_WEBGL);
        try {
            // The exported image already matches Unity's row order and straight alpha.
            if (flip) gl.pixelStorei(gl.UNPACK_FLIP_Y_WEBGL, false);
            if (premultiply) gl.pixelStorei(gl.UNPACK_PREMULTIPLY_ALPHA_WEBGL, false);
            if (immutableStorage) {
                gl.texSubImage2D(gl.TEXTURE_2D, level, 0, 0, gl.RGBA, gl.UNSIGNED_BYTE, image);
            } else {
                gl.texImage2D(gl.TEXTURE_2D, level, gl.RGBA, gl.RGBA, gl.UNSIGNED_BYTE, image);
            }
        } finally {
            if (premultiply) gl.pixelStorei(gl.UNPACK_PREMULTIPLY_ALPHA_WEBGL, premultiply);
            if (flip) gl.pixelStorei(gl.UNPACK_FLIP_Y_WEBGL, flip);
        }
    }

    function configureWebGl1Npot(gl) {
        const target = gl.TEXTURE_2D;
        const filter = gl.getTexParameter(target, gl.TEXTURE_MIN_FILTER);
        if (filter !== gl.NEAREST && filter !== gl.LINEAR) {
            const nearest = filter === gl.NEAREST_MIPMAP_NEAREST || filter === gl.NEAREST_MIPMAP_LINEAR;
            gl.texParameteri(target, gl.TEXTURE_MIN_FILTER, nearest ? gl.NEAREST : gl.LINEAR);
        }
        gl.texParameteri(target, gl.TEXTURE_WRAP_S, gl.CLAMP_TO_EDGE);
        gl.texParameteri(target, gl.TEXTURE_WRAP_T, gl.CLAMP_TO_EDGE);
    }

    async function replaceTexture(gl, state, texture, job, entry, unpackBuffer) {
        const base = String(baseUrl() || '').replace(/\/+$/, '');
        if (!base) {
            throw new Error('MiQGame remote texture CDN is not configured');
        }
        // WebGL 1 samples non-power-of-two textures at level zero with clamp wrapping.
        const first = job.levels[0];
        const webGl1Npot = !job.immutableStorage && (!isPowerOfTwo(first.width) || !isPowerOfTwo(first.height));
        const levels = webGl1Npot ? job.levels.slice(0, 1) : job.levels;
        const storage = state.allocated.get(texture);
        const extension = gl.getExtension('WEBGL_compressed_texture_astc');
        const blockSize = entry.astcBlockSize;
        const astcPrefix = entry.srgb ? 'COMPRESSED_SRGB8_ALPHA8_ASTC' : 'COMPRESSED_RGBA_ASTC';
        const astcFormat = extension && extension[`${astcPrefix}_${blockSize}x${blockSize}_KHR`];
        const candidates = [];
        if (astcFormat) {
            candidates.push({ name: 'astc', format: astcFormat });
        }
        for (const variant of BLOCK_VARIANTS) {
            if (!entry[variant.name + 'Url'] ||
                (variant.name === 'dxt' && (first.width % 4 !== 0 || first.height % 4 !== 0))) {
                continue;
            }
            const extensionName = entry.srgb && variant.srgbExtension ? variant.srgbExtension : variant.extension;
            const supported = gl.getExtension(extensionName);
            const format = supported && supported[entry.srgb ? variant.srgbFormat : variant.format];
            if (format) {
                candidates.push({ name: variant.name, format });
            }
        }

        let variant = 'png';
        let internalFormat = job.immutableStorage ? (entry.srgb ? gl.SRGB8_ALPHA8 : gl.RGBA8) : gl.RGBA;
        let data;
        const missing = [];
        for (const candidate of candidates) {
            if (storage && storage[2] !== candidate.format) continue;
            const miss = entry.missing && entry.missing[candidate.name];
            if (!storage && miss && miss.base === base && miss.until > now()) continue;
            try {
                const blocks = await sharedVariant(base, entry, candidate.name, job.baseLevel, levels);
                data = blocks.slice(job.baseLevel, job.baseLevel + levels.length);
                variant = candidate.name;
                internalFormat = candidate.format;
                break;
            } catch (error) {
                if (error && error.status === 404) missing.push(candidate.name);
                if (state.jobs.get(texture) !== job) {
                    return;
                }
            }
        }
        if (data === undefined) {
            if (storage && storage[2] !== internalFormat) {
                throw new Error('Incompatible immutable storage for texture ' + entry.id);
            }
            data = await sharedVariant(base, entry, 'png', job.baseLevel, levels);
        }
        if (state.jobs.get(texture) !== job) {
            return;
        }
        if (gl.isContextLost()) {
            cancel(state, texture, 'WebGL context lost');
            return;
        }
        withBinding(gl, texture, () => {
            const previousUnpack = unpackBuffer();
            if (previousUnpack) {
                gl.bindBuffer(gl.PIXEL_UNPACK_BUFFER, null);
            }
            try {
                if (job.immutableStorage && !storage) {
                    allocateStorage(gl, state, texture, [gl.TEXTURE_2D, levels.length, internalFormat, first.width, first.height]);
                }
                if (webGl1Npot) {
                    configureWebGl1Npot(gl);
                }
                for (const [level, { width, height }] of levels.entries()) {
                    if (variant === 'png') {
                        uploadPng(gl, level, data[level], job.immutableStorage);
                    } else if (job.immutableStorage) {
                        gl.compressedTexSubImage2D(gl.TEXTURE_2D, level, 0, 0, width, height, internalFormat, data[level]);
                    } else {
                        gl.compressedTexImage2D(gl.TEXTURE_2D, level, internalFormat, width, height, 0, data[level]);
                    }
                }
            } finally {
                if (previousUnpack) {
                    gl.bindBuffer(gl.PIXEL_UNPACK_BUFFER, previousUnpack);
                }
            }
        });
        // A shared atlas can be uploaded by several bundles in sequence.
        // Remember only confirmed misses with a working fallback, never decoded pixels.
        for (const name of missing) {
            if (!entry.missing) entry.missing = {};
            entry.missing[name] = { base, until: now() + 10000 };
        }
        job.resolve({ id: job.id, variant });
    }

    return {
        activeTexture(gl, unit) {
            contextState(gl).unit = unit;
        },
        bindTexture(gl, target, texture) {
            if (target === gl.TEXTURE_2D) {
                const state = contextState(gl);
                state.bound.set(state.unit, texture);
            }
        },
        deferStorage(gl, args) {
            const [target, , format, width, height] = args;
            if (target !== gl.TEXTURE_2D) {
                return false;
            }
            const state = contextState(gl);
            const texture = currentTexture(gl, state);
            if (!texture) {
                return false;
            }
            flushTexture(gl);
            cancel(state, texture, 'Texture storage replaced');
            if (format === ETC1_RGB) {
                // The older framework defers ETC1 storage. Apply it for ordinary ETC1 uploads.
                allocateStorage(gl, state, texture, Array.from(args));
                return true;
            }
            const candidateRgba = (format === gl.RGBA8 || format === gl.SRGB8_ALPHA8) &&
                (usesRgbaPlaceholder(width, height) || rgbaSizes.has(width + '/' + height));
            if (!candidateRgba && !isMarkerFormat(format)) {
                return false;
            }
            // Keep the allocation pending across turns until an upload or a GL consumer needs it.
            state.storage.set(texture, Array.from(args));
            return true;
        },
        flushStorage,
        flushTexture,
        beforeWrite(gl, target) {
            if (target === gl.TEXTURE_2D) {
                flushTexture(gl);
                const state = contexts.get(gl);
                const texture = currentTexture(gl, state);
                if (texture) {
                    cancel(state, texture, 'Texture contents replaced');
                }
            }
        },
        deleteTexture(gl, texture) {
            const state = contexts.get(gl);
            if (!state) {
                return;
            }
            state.storage.delete(texture);
            state.allocated.delete(texture);
            for (const [unit, bound] of state.bound) {
                if (bound === texture) {
                    state.bound.delete(unit);
                }
            }
            cancel(state, texture, 'Texture deleted');
        },
        intercept(gl, subImage, args, heap, pixelUnpackBuffer, unpackBuffer = () => null, webglVersion = 2, rgba = false, textures) {
            const state = contexts.get(gl);
            let texture = currentTexture(gl, state);
            const format = args[subImage ? 6 : 2];
            const level = args[1];
            const width = args[subImage ? 4 : 3];
            const height = args[subImage ? 5 : 4];
            const size = rgba ? width * height * 4 : args[subImage ? 7 : 6];
            const pointer = args[rgba || subImage ? 8 : 7];
            const immutableStorage = webglVersion >= 2;
            const markerFormat = rgba
                ? args[6] === gl.RGBA && args[7] === gl.UNSIGNED_BYTE
                : immutableStorage ? isMarkerFormat(format) : format === ETC1_RGB;
            const canIntercept = texture && !pixelUnpackBuffer && args[0] === gl.TEXTURE_2D &&
                (!subImage || (args[2] === 0 && args[3] === 0)) && markerFormat;
            if (canIntercept && level > 0 &&
                matchesMipMarker(heap, pointer, size, level, width, height, state.jobs.get(texture), rgba)) {
                return true;
            }
            const firstUpload = canIntercept && level === 0 && (!rgba || (pointer >>> 0) + size <= heap.length);
            const reduced = firstUpload ? reducedMarker(heap, pointer, size, width, height, rgba) : null;
            const baseLevel = reduced ? reduced.level : 0;
            const id = reduced ? reduced.id : firstUpload ? markerId(heap, pointer, size) : null;
            const entry = id ? entries.get(id) : null;
            if (!id || (rgba && !reduced && (!entry || entry.width !== width || entry.height !== height ||
                !usesRgbaPlaceholder(width, height)))) {
                if (args[0] === gl.TEXTURE_2D) {
                    this.beforeWrite(gl, args[0]);
                }
                return false;
            }
            const pendingStorage = state.storage.get(texture);
            state.storage.delete(texture);
            const existing = state.jobs.get(texture);
            if (existing && existing.id === id && existing.baseLevel === baseLevel && !existing.failed) {
                return true;
            }
            cancel(state, texture, 'Texture upload replaced');

            const job = { id, failed: false, immutableStorage, rgba, baseLevel, levels: entry ? entry.levels.slice(baseLevel) : [] };
            job.promise = new Promise((resolve, reject) => {
                job.resolve = resolve;
                job.reject = error => {
                    job.failed = true;
                    reject(error);
                };
            });
            // Many textures are consumed by rendering only and have no waiter.
            job.promise.catch(() => {});
            if (!jobsById.has(id)) jobsById.set(id, []);
            jobsById.get(id).push(job);
            state.jobs.set(texture, job);

            try {
                const storage = state.allocated.get(texture);
                if (!immutableStorage && entry?.srgb) {
                    throw new Error('MiQGame sRGB textures require WebGL 2');
                }
                const allocation = storage || pendingStorage;
                const first = job.levels[0];
                if (!first || first.width !== width || first.height !== height ||
                    (allocation && (allocation[1] !== job.levels.length || allocation[3] !== width || allocation[4] !== height))) {
                    throw new Error('Missing or incompatible manifest entry for texture ' + id);
                }
                if (immutableStorage && storage && isMarkerFormat(storage[2])) {
                    const fresh = replaceMarkerStorage(gl, state, texture, textures);
                    if (fresh !== texture) {
                        state.jobs.delete(texture);
                        texture = fresh;
                        state.jobs.set(texture, job);
                    }
                }
                if (!state.allocated.has(texture)) {
                    const placeholderFormat = immutableStorage ? gl.RGBA8 : gl.RGBA;
                    gl.texImage2D(gl.TEXTURE_2D, 0, placeholderFormat, 1, 1, 0, gl.RGBA, gl.UNSIGNED_BYTE, null);
                }
                replaceTexture(gl, state, texture, job, entry, unpackBuffer).catch(job.reject);
            } catch (error) {
                job.reject(error);
            }
            return true;
        },
        whenReady(id) {
            const jobs = jobsById.get(id);
            const job = jobs && jobs[jobs.length - 1];
            return job ? job.promise : Promise.reject(new Error('Remote texture upload has not started: ' + id));
        },
    };
}
