namespace Novilune
{
    public enum VmStatus : byte
    {
        Ready = 0,
        Running = 1,
        Completed = 2,
        Suspended = 3,
        Faulted = 4,
    }

    public readonly struct VmResult
    {
        public VmStatus Status { get; }
        public int ResultCount { get; }
        public string? ErrorMessage { get; }
        public LuaValue ErrorObject { get; }
        public int FaultPc { get; }

        public bool IsSuccess => Status == VmStatus.Completed;

        VmResult(VmStatus status, int resultCount, string? errorMessage, LuaValue errorObject, int faultPc)
        {
            Status = status;
            ResultCount = resultCount;
            ErrorMessage = errorMessage;
            ErrorObject = errorObject;
            FaultPc = faultPc;
        }

        public static VmResult Completed(int resultCount)
            => new(VmStatus.Completed, resultCount, null, LuaValue.Nil, -1);

        public static VmResult Suspended(int yieldCount)
            => new(VmStatus.Suspended, yieldCount, null, LuaValue.Nil, -1);

        public static VmResult Faulted(string errorMessage, int faultPc)
            => new(VmStatus.Faulted, 0, errorMessage, new LuaValue(errorMessage), faultPc);

        public static VmResult Faulted(LuaValue errorObject, int faultPc)
            => new(VmStatus.Faulted, 0, errorObject.AsObject is string s ? s : errorObject.ToString(), errorObject, faultPc);
    }
}
