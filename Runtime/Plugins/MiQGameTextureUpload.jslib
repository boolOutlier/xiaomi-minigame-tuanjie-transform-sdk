function miQGameTexturePostset(name, action) {
    var symbol = '_' + name;
    return '(function (original) {\n' +
        symbol + ' = function () {\n' +
        '    var textureUpload = typeof GameGlobal !== "undefined" && GameGlobal.MiQGameTextureUpload;\n' +
        '    var context = GLctx;\n' +
        '    if (!textureUpload || !context || !GL.currentContext) return original.apply(this, arguments);\n' +
        action + '\n' +
        '    return original.apply(this, arguments);\n' +
        '};\n' +
        '})(' + symbol + ');';
}

var miQGameTextureLibrary = {
    glActiveTexture__postset: miQGameTexturePostset('glActiveTexture',
        'textureUpload.activeTexture(context, arguments[0]);'),
    glBindTexture__postset: miQGameTexturePostset('glBindTexture',
        'textureUpload.bindTexture(context, arguments[0], GL.textures[arguments[1]] || null);'),
    glDeleteTextures__postset: miQGameTexturePostset('glDeleteTextures',
        'for (var i = 0; i < arguments[0]; i++) {\n' +
        '    var texture = GL.textures[HEAPU32[(arguments[1] >>> 2) + i]];\n' +
        '    if (texture) textureUpload.deleteTexture(context, texture);\n' +
        '}'),
    glTexStorage2D__postset: miQGameTexturePostset('glTexStorage2D',
        'if (GL.currentContext.version >= 2 && textureUpload.deferStorage(context, arguments)) return;'),
};

['glCompressedTexImage2D', 'glCompressedTexSubImage2D', 'glTexImage2D', 'glTexSubImage2D'].forEach(function (name) {
    var subImage = name.indexOf('SubImage') !== -1;
    var rgba = name.indexOf('Compressed') === -1;
    miQGameTextureLibrary[name + '__postset'] = miQGameTexturePostset(name,
        'if (textureUpload.intercept(context, ' + subImage + ', arguments, HEAPU8,\n' +
        '    context.currentPixelUnpackBufferBinding, function () {\n' +
        '        return GL.buffers[context.currentPixelUnpackBufferBinding] || null;\n' +
        '    }, GL.currentContext.version, ' + rgba + ', GL.textures)) return;');
});
['glCopyTexImage2D', 'glCopyTexSubImage2D'].forEach(function (name) {
    miQGameTextureLibrary[name + '__postset'] = miQGameTexturePostset(name,
        'textureUpload.beforeWrite(context, arguments[0]);');
});
['glGetTexParameterfv', 'glGetTexParameteriv', 'glGenerateMipmap'].forEach(function (name) {
    miQGameTextureLibrary[name + '__postset'] = miQGameTexturePostset(name,
        'if (arguments[0] === context.TEXTURE_2D) textureUpload.flushTexture(context);');
});
[
    'glDrawArrays', 'glDrawElements', 'glDrawArraysInstanced', 'glDrawElementsInstanced',
    'glDrawRangeElements',
].forEach(function (name) {
    miQGameTextureLibrary[name + '__postset'] = miQGameTexturePostset(name, 'textureUpload.flushStorage(context);');
});

miQGameTextureLibrary.glFramebufferTexture2D__postset = miQGameTexturePostset('glFramebufferTexture2D',
    'if (arguments[2] === context.TEXTURE_2D && arguments[3]) textureUpload.flushStorage(context, GL.textures[arguments[3]] || null);');

mergeInto(LibraryManager.library, miQGameTextureLibrary);
