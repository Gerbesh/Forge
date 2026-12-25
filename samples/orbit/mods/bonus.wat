(module
  (func (export "score") (param $base i32) (param $hits i32) (param $turn i32) (result i32)
    (i32.add (local.get $base) (i32.mul (local.get $hits) (i32.const 2)))))
