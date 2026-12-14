#nullable enable
using System;
using System.IO;
using UnityEditor.AssetImporters;
using UnityEngine;

namespace Novilune.Unity.Editor
{
    /// <summary>
    /// `.lua`（UTF-8 ソース）および `.nlc`（Novilune コンパイル済みバイナリ）を
    /// Unity 標準の <see cref="TextAsset"/> として無損失インポートする ScriptedImporter。
    /// Inspector からのドラッグ＆ドロップおよび Resources.Load&lt;TextAsset&gt; にそのまま対応する。
    /// </summary>
    [ScriptedImporter(1, new[] { "lua", "nlc" })]
    public sealed class NoviluneScriptImporter : ScriptedImporter
    {
        public override void OnImportAsset(AssetImportContext ctx)
        {
            var rawBytes = File.ReadAllBytes(ctx.assetPath);
            var asset = new TextAsset(new ReadOnlySpan<byte>(rawBytes));
            asset.name = Path.GetFileNameWithoutExtension(ctx.assetPath);
            ctx.AddObjectToAsset("main", asset);
            ctx.SetMainObject(asset);
        }
    }
}
