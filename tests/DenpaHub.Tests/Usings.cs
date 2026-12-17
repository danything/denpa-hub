// TUnit のときと同じく、テストを並べて流す (テストごとに偽の上流とハブを立てる)
[assembly: Parallelize(Scope = ExecutionScope.MethodLevel)]
