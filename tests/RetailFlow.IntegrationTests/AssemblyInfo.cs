// Each fixture boots a whole Api host. Serilog's bootstrap logger is process-static, so two
// hosts starting at once race to freeze it; integration tests run one collection at a time.
[assembly: CollectionBehavior(DisableTestParallelization = true)]
