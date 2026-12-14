#nullable enable
using System;
using UnityEngine;

namespace Novilune.Unity
{
    /// <summary>
    /// Unity の Update ループへ <see cref="NoviluneUnityHost"/> の実行と協調的 Yield/Resume を統合するランナー。
    /// `wait(seconds)` / `wait_frame()` を呼ぶ Lua スクリプトをフレーム跨ぎでゼロアロケ継続できる。
    /// </summary>
    public sealed class NoviluneRunner : MonoBehaviour
    {
        [SerializeField] TextAsset? scriptAsset = null;
        [SerializeField] int instructionBudget = 1_000_000;
        [SerializeField] bool runOnStart = true;

        readonly LuaValue[] _resumeArgBuffer = new LuaValue[1];
        NoviluneUnityHost? _host;
        bool _waitingSeconds;
        bool _waitingFrame;
        double _waitRemaining;
        double _waitElapsed;

        public NoviluneUnityHost? Host => _host;
        public bool IsSuspended => _host != null && _host.Vm.Status == VmStatus.Suspended;

        void Start()
        {
            if (runOnStart && scriptAsset != null)
            {
                RunTextAsset(scriptAsset);
            }
        }

        public VmResult RunTextAsset(TextAsset asset, NoviluneUnityHostOptions? options = null)
        {
            EnsureHost(options);
            var proto = _host!.LoadTextAsset(asset);
            return HandleResult(_host.Execute(proto));
        }

        public VmResult RunSource(string luaSource, string sourceName = "<runner>", NoviluneUnityHostOptions? options = null)
        {
            EnsureHost(options);
            var proto = _host!.Compile(luaSource, sourceName);
            return HandleResult(_host.Execute(proto));
        }

        void Update()
        {
            if (_host == null || _host.Vm.Status != VmStatus.Suspended)
            {
                return;
            }

            if (_waitingFrame)
            {
                _waitingFrame = false;
                _resumeArgBuffer[0] = new LuaValue((double)Time.deltaTime);
                HandleResult(_host.Resume(_resumeArgBuffer));
                return;
            }

            if (_waitingSeconds)
            {
                var dt = (double)Time.deltaTime;
                _waitRemaining -= dt;
                _waitElapsed += dt;
                if (_waitRemaining <= 0.0)
                {
                    _waitingSeconds = false;
                    _resumeArgBuffer[0] = new LuaValue(_waitElapsed);
                    _waitElapsed = 0.0;
                    HandleResult(_host.Resume(_resumeArgBuffer));
                }
            }
        }

        void EnsureHost(NoviluneUnityHostOptions? options)
        {
            if (_host != null) { return; }
            var opts = options ?? new NoviluneUnityHostOptions
            {
                InstructionBudget = instructionBudget,
            };
            _host = new NoviluneUnityHost(opts);
        }

        VmResult HandleResult(VmResult result)
        {
            _waitingFrame = false;
            _waitingSeconds = false;

            if (result.Status == VmStatus.Suspended && _host != null)
            {
                var yields = _host.Vm.GetYieldValues();
                if (yields.Length > 0 && yields[0].AsObject is string tag)
                {
                    if (tag == NoviluneUnityHost.YieldTagWaitFrame)
                    {
                        _waitingFrame = true;
                    }
                    else if (tag == NoviluneUnityHost.YieldTagWaitSeconds)
                    {
                        _waitingSeconds = true;
                        _waitElapsed = 0.0;
                        _waitRemaining = yields.Length > 1 && yields[1].TryGetDouble(out var sec) ? sec : 0.0;
                    }
                }
            }
            else if (result.Status == VmStatus.Faulted)
            {
                Debug.LogError($"[NoviluneRunner] Runtime error: {result.ErrorMessage} (pc={result.FaultPc})");
            }

            return result;
        }
    }
}
