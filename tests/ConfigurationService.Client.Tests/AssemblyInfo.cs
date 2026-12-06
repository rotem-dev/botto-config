// One test at a time: the tests move a fake clock while the client works on real threads, so a crowded thread pool makes them flaky.
[assembly: CollectionBehavior(DisableTestParallelization = true)]
