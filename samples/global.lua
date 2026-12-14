--- グローバルスコープテスト

-- =========================
-- グローバル定義
-- =========================

-- プリミティブ型
Integer = 42
Number = 3.14
String = "Hello, World!"

-- 関数
function Add(a, b)
    return a + b
end

Sub = function(a, b)
    return a - b
end


-- テーブル型
-- Array
TableArray_Integer = { 1, 2, 3, 4, 5 }
TableArray_String = { "a", "b", "c" }
TableArray_Function = { function() return 1 end, function() return 2 end }
TableArray_Nested = { { 1, 2 }, { 3, 4 }, { 5, 6 } }
TableArray_Combine = { 1, "two", 3.0, "four", { 5, 6 }, function() return 7 end }

-- Dictionary
TableDict_Integer = { [1] = "one", [2] = "two", [3] = "three" }
TableDict_String = { ["a"] = 1, ["b"] = 2, ["c"] = 3 }
TableDict_Function = { [function() return 1 end] = "one", [function() return 2 end] = "two" }
TableDict_Nested = { ["nested"] = { ["key"] = "value" } }
TableDict_Combine = { [1] = "one", ["two"] = 2, [3.0] = "three", ["four"] = 4, [function() return 5 end ] = "five" }

